using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CliWrap;
using Microsoft.Playwright;

namespace ForgeTrust.RazorWire.IntegrationTests;

/// <summary>Keeps the package proof serial without starting a browser before the test can skip.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LikeC4PackageProofCollection
{
    /// <summary>Gets the fixture-free collection name for the opt-in package proof.</summary>
    public const string Name = nameof(LikeC4PackageProofCollection);
}

[Collection(LikeC4PackageProofCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AppSurfaceDocsLikeC4PackageConsumerPlaywrightTests : IAsyncLifetime
{
    private const string ProofDirectoryVariable = "APPSURFACE_DOCS_LIKEC4_PROOF_DIRECTORY";
    private const string PayloadAttribute = "data-appsurfacedocs-fence-payload";
    private readonly AppSurfaceDocsVersionSwitchPlaywrightFixture _fixture = new();

    // Start only after Skip.If, but let xUnit report teardown failures separately from test failures.
    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => _fixture.DisposeAsync();

    [SkippableFact]
    public async Task PackedConsumer_RendersLiveAndPrefixedStaticDiagramsWithoutExternalRequests()
    {
        var proofDirectory = Environment.GetEnvironmentVariable(ProofDirectoryVariable);
        Skip.If(string.IsNullOrWhiteSpace(proofDirectory),
            $"Set {ProofDirectoryVariable} to the package proof work directory to run this browser check.");
        var consumerDirectory = TestPathUtils.PathUnder(proofDirectory!, "consumer");
        var exportDirectory = TestPathUtils.PathUnder(proofDirectory!, "static-export");

        await _fixture.InitializeAsync();
        await using var host = await PackagedConsumerHost.StartAsync(consumerDirectory);
        await VerifyDiagramPageAsync(host.DocumentUrl, host.Port, ReducedMotion.NoPreference, AssertLiveDiagramPageAsync);

        var routeManifestPath = TestPathUtils.PathUnder(exportDirectory, ".appsurface-docs-route-manifest.json");
        var canonicalArtifactPath = ResolveCanonicalArtifactPath(routeManifestPath, "architecture.md");
        var staticDocumentPath = TestPathUtils.PathUnder(exportDirectory, canonicalArtifactPath.Split('/'));
        Assert.True(File.Exists(staticDocumentPath), $"The canonical static page was not found at {staticDocumentPath}.");
        var packageVersion = ReadPackageVersion(consumerDirectory);
        var staticPrefix = $"/product/docs/releases/{packageVersion}";
        Assert.StartsWith(staticPrefix + "/docs/", "/" + canonicalArtifactPath.TrimStart('/'), StringComparison.Ordinal);

        await using var staticHost = await AppSurfaceDocsVersionSwitchStaticHost.StartAsync(exportDirectory);
        var staticBase = new Uri(staticHost.BaseUrl);
        var staticDocumentUrl = new Uri(staticBase, "/" + canonicalArtifactPath.TrimStart('/')).AbsoluteUri;
        await VerifyDiagramPageAsync(
            staticDocumentUrl,
            staticBase.Port,
            ReducedMotion.Reduce,
            (page, _) => AssertStaticDiagramPageAsync(page, staticPrefix));
    }

    private async Task VerifyDiagramPageAsync(
        string documentUrl,
        int allowedPort,
        ReducedMotion reducedMotion,
        Func<IPage, ILocator, Task> assertPage)
    {
        var externalRequests = new ConcurrentQueue<string>();
        var errors = new ConcurrentQueue<string>();
        await using var context = await _fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ReducedMotion = reducedMotion,
            ViewportSize = new ViewportSize { Width = 1440, Height = 1000 }
        });
        await RestrictRequestsToLoopbackAsync(context, allowedPort, externalRequests);
        var page = await context.NewPageAsync();
        page.PageError += (_, error) => errors.Enqueue(error);

        var response = await page.GotoAsync(documentUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = 60_000
        });
        Assert.NotNull(response);
        Assert.Equal((int)HttpStatusCode.OK, response.Status);

        var mounts = GetPayloadMounts(page);
        var sidebar = await FindPayloadMountAsync(mounts, "sidebar");
        var counter = await FindPayloadMountAsync(mounts, "counter");
        await WaitForDiagramAsync(sidebar);
        await WaitForDiagramAsync(counter);

        await AssertEmbeddedControlsAsync(page, sidebar);
        await ExerciseDiagramAndSequenceInteractionsAsync(sidebar, counter);
        await assertPage(page, sidebar);
        await AssertLinkedSequenceAsync(await FindPayloadMountAsync(mounts, "index"));

        Assert.Empty(externalRequests);
        Assert.Empty(errors);
    }

    private static async Task AssertLiveDiagramPageAsync(IPage page, ILocator sidebar)
    {
        await AssertThemeChangesKeepWalkthroughAsync(page, sidebar);
        await AssertInvalidPayloadsAreIsolatedAsync(page, sidebar);
    }

    private static async Task AssertStaticDiagramPageAsync(IPage staticPage, string staticPrefix)
    {
        var overview = await FindPayloadMountAsync(GetPayloadMounts(staticPage), "package_overview");

        var moduleScripts = staticPage.Locator(
            "script[type='module'][data-appsurfacedocs-fence-provider='likec4'][data-appsurfacedocs-fence-asset]");
        Assert.True(await moduleScripts.CountAsync() > 0);
        for (var index = 0; index < await moduleScripts.CountAsync(); index++)
        {
            var source = await moduleScripts.Nth(index).GetAttributeAsync("src");
            Assert.StartsWith(staticPrefix + "/docs/_fence-assets/likec4/", source, StringComparison.Ordinal);
        }

        await FollowLinkedViewAsync(overview, "ASP.NET Core MVC");
        await overview.GetByText("Docs host", new LocatorGetByTextOptions
        {
            Exact = true
        }).WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 30_000 });
        await overview.GetByText("Package consumer", new LocatorGetByTextOptions
        {
            Exact = true
        }).WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 30_000 });
    }

    private static async Task AssertLinkedSequenceAsync(ILocator overview)
    {
        await FollowLinkedViewAsync(overview, "Island");
        await Assertions.Expect(overview.GetByRole(AriaRole.Radio, new() { Name = "Sequence", Exact = true }))
            .ToBeCheckedAsync();
        // A stale view can briefly show the sequence title before restoring the overview.
        await GetButton(overview, "Start").ClickAsync();
        await GetButton(overview, "Next").ClickAsync();
        await Assertions.Expect(overview.GetByText("Step 2 / 8", new() { Exact = true })).ToBeVisibleAsync();
    }

    private static async Task FollowLinkedViewAsync(ILocator overview, string elementName)
    {
        await WaitForDiagramAsync(overview);
        var node = overview.Locator(".likec4-element-node").Filter(new() { HasTextString = elementName });
        await Assertions.Expect(node).ToHaveCountAsync(1);
        // Scrolling between diagrams can leave the hover action inert until the pointer moves.
        await node.ClickAsync();
        var navigateToView = GetButton(node, "Navigate to view");
        await Assertions.Expect(navigateToView).ToBeEnabledAsync();
        await navigateToView.ClickAsync();
    }

    private static ILocator GetPayloadMounts(IPage page) => page.Locator(
        "[data-appsurfacedocs-fence-provider='likec4'][data-appsurfacedocs-fence-asset][data-appsurfacedocs-fence-payload]");

    private static async Task<ILocator> FindPayloadMountAsync(ILocator mounts, string expectedViewId)
    {
        var count = await mounts.CountAsync();
        for (var index = 0; index < count; index++)
        {
            var mount = mounts.Nth(index);
            var payload = await mount.GetAttributeAsync(PayloadAttribute);
            if (string.IsNullOrWhiteSpace(payload))
            {
                continue;
            }

            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.TryGetProperty("viewId", out var viewId)
                && string.Equals(viewId.GetString(), expectedViewId, StringComparison.Ordinal))
            {
                return mount;
            }
        }

        throw new InvalidOperationException($"The rendered LikeC4 page has no payload mount for view '{expectedViewId}'.");
    }

    private static async Task WaitForDiagramAsync(ILocator mount)
    {
        await mount.Locator("svg").First.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 60_000
        });
    }

    private static async Task AssertInvalidPayloadsAreIsolatedAsync(IPage page, ILocator mount)
    {
        // A single mutation can insert several fences during navigation. Bad payloads must fail locally.
        await mount.EvaluateAsync(
            """
            source => {
                const group = document.createElement('div');
                group.id = 'payload-test';
                const attribute = 'data-appsurfacedocs-fence-payload';
                const valid = source.getAttribute(attribute);
                for (const value of ['null', JSON.stringify({ ...JSON.parse(valid), viewId: 'missing-view' }), valid]) {
                    const copy = source.cloneNode(false);
                    copy.removeAttribute('id');
                    copy.setAttribute(attribute, value);
                    group.append(copy);
                }
                source.after(group);
            }
            """);
        var group = page.Locator("#payload-test");
        await Assertions.Expect(group.GetByText("The architecture viewer is unavailable.")).ToHaveCountAsync(2);
        await WaitForDiagramAsync(group.Locator(":scope > :last-child"));
        await group.EvaluateAsync("element => element.remove()");
    }

    private static async Task AssertEmbeddedControlsAsync(IPage page, ILocator mount)
    {
        var toolbar = mount.Locator("[data-panel='navigation']");
        var flow = mount.Locator(".react-flow");
        await page.SetViewportSizeAsync(1200, 920);
        await page.Locator(".docs-outline-shell[data-outline-enhanced='true']").WaitForAsync();
        Assert.True(await toolbar.EvaluateAsync<bool>(
            """
            bar => {
                bar.scrollIntoView({ block: 'start', behavior: 'instant' });
                const { x, y, width, height } = bar.getBoundingClientRect();
                const hit = document.elementFromPoint(x + width / 2, y + height / 2);
                return !!hit?.closest('.docs-outline-shell');
            }
            """), "The sticky Docs outline must receive clicks when a diagram scrolls behind it.");

        await page.SetViewportSizeAsync(320, 720);
        await mount.EvaluateAsync("el => el.scrollIntoView({ block: 'center', behavior: 'instant' })");
        await GetButton(mount, "Start").ClickAsync(new LocatorClickOptions { Trial = true });
        await GetVariantLabel(mount, "Diagram").ClickAsync(new LocatorClickOptions { Trial = true });
        var barBounds = await toolbar.BoundingBoxAsync();
        var flowBounds = await flow.BoundingBoxAsync();
        Assert.NotNull(barBounds);
        Assert.NotNull(flowBounds);
        Assert.True(barBounds.Y + barBounds.Height <= flowBounds.Y + 1, "The toolbar must reserve space above the canvas.");

        var picker = mount.Locator("[data-likec4-breadcrumbs-dropdown]");
        await toolbar.Locator(".likec4-navigation-panel__breadcrumb").ClickAsync();
        await picker.Locator(".likec4-navlink__root").Last.ClickAsync(new LocatorClickOptions { Trial = true });
        var pickerBounds = await picker.BoundingBoxAsync();
        Assert.NotNull(pickerBounds);
        Assert.True(pickerBounds.X + pickerBounds.Width <= flowBounds.X + flowBounds.Width + 1);
        Assert.True(pickerBounds.Y + pickerBounds.Height <= flowBounds.Y + flowBounds.Height + 1);
        await page.Keyboard.PressAsync("Escape");

        // Exercise the actual shadow DOM cascade, including the offline archive's style policy.
        await mount.EvaluateAsync(
            """
            el => {
                el.style.setProperty('--docs-color-surface-raised', 'rgb(30, 45, 60)');
                el.style.setProperty('--docs-color-surface-code', 'rgb(12, 23, 34)');
            }
            """);
        await Assertions.Expect(toolbar).ToHaveCSSAsync("background-color", "rgb(30, 45, 60)");
        await Assertions.Expect(flow).ToHaveCSSAsync("background-color", "rgb(12, 23, 34)");
        await AssertResizableWalkthroughAsync(page, mount);
        await mount.EvaluateAsync(
            """
            el => {
                el.style.removeProperty('--docs-color-surface-raised');
                el.style.removeProperty('--docs-color-surface-code');
            }
            """);
        await page.SetViewportSizeAsync(1440, 1000);
    }

    private static async Task AssertResizableWalkthroughAsync(IPage page, ILocator mount)
    {
        await page.SetViewportSizeAsync(430, 840);
        await GetVariantLabel(mount, "Diagram").ClickAsync();
        await GetButton(mount, "Start").ClickAsync();
        await GetButton(mount, "Next").ClickAsync();
        await Assertions.Expect(mount.GetByText("Step 2 / 8", new LocatorGetByTextOptions { Exact = true })).ToBeVisibleAsync();

        var handle = mount.GetByRole(AriaRole.Separator, new LocatorGetByRoleOptions { Name = "Resize panel" });
        await Assertions.Expect(handle.Locator("..")).ToHaveCSSAsync("background-color", "rgb(30, 45, 60)");
        await handle.HoverAsync();
        var before = await handle.BoundingBoxAsync();
        Assert.NotNull(before);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(before.X + 120, before.Y + before.Height / 2, new MouseMoveOptions { Steps = 5 });
        await page.Mouse.UpAsync();
        var after = await handle.BoundingBoxAsync();
        Assert.NotNull(after);
        Assert.True(after.X > before.X, "Dragging the walkthrough divider should widen the outline.");
        await GetButton(mount, "Zoom In").ClickAsync(new LocatorClickOptions { Trial = true });
        await GetButton(mount, "Fit View").ClickAsync(new LocatorClickOptions { Trial = true });
        await mount.Locator(".mantine-CloseButton-root").ClickAsync();
        await GetVariantLabel(mount, "Sequence").ClickAsync();
    }

    private static async Task AssertThemeChangesKeepWalkthroughAsync(IPage page, ILocator mount)
    {
        var viewer = mount.Locator(".likec4-shadow-root");
        await page.EmulateMediaAsync(new PageEmulateMediaOptions { ColorScheme = ColorScheme.Dark });
        await page.EvaluateAsync("document.documentElement.style.colorScheme = 'light dark'");
        await Assertions.Expect(viewer).ToHaveAttributeAsync("data-mantine-color-scheme", "dark");
        await page.EmulateMediaAsync(new PageEmulateMediaOptions { ColorScheme = ColorScheme.Light });
        await Assertions.Expect(viewer).ToHaveAttributeAsync("data-mantine-color-scheme", "light");
        await page.EvaluateAsync("document.documentElement.style.colorScheme = 'dark'");
        await Assertions.Expect(viewer).ToHaveAttributeAsync("data-mantine-color-scheme", "dark");
        Assert.True(await GetButton(mount, "Back").IsEnabledAsync());
    }

    private static async Task ExerciseDiagramAndSequenceInteractionsAsync(ILocator sidebar, ILocator counter)
    {
        var diagramVariant = sidebar.GetByRole(AriaRole.Radio, new LocatorGetByRoleOptions
        {
            Name = "Diagram",
            Exact = true
        });
        var sequenceVariant = sidebar.GetByRole(AriaRole.Radio, new LocatorGetByRoleOptions
        {
            Name = "Sequence",
            Exact = true
        });
        Assert.True(await sequenceVariant.IsCheckedAsync());
        await GetVariantLabel(sidebar, "Diagram").ClickAsync();
        Assert.True(await diagramVariant.IsCheckedAsync());
        await ExerciseDiagramControlsAsync(sidebar);
        await GetVariantLabel(sidebar, "Sequence").ClickAsync();
        Assert.True(await sequenceVariant.IsCheckedAsync());
        await AssertSequenceInstancesAreIndependentAsync(sidebar, counter);
    }

    private static async Task AssertSequenceInstancesAreIndependentAsync(ILocator first, ILocator second)
    {
        var firstStart = GetButton(first, "Start");
        var secondStart = GetButton(second, "Start");
        await firstStart.ClickAsync();
        var firstNext = GetButton(first, "Next");
        var firstBack = GetButton(first, "Back");
        await firstNext.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await firstBack.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.True(await firstBack.IsDisabledAsync());
        await GetButton(first, "Fit View").ClickAsync(new LocatorClickOptions { Trial = true });

        await secondStart.ClickAsync();
        var secondNext = GetButton(second, "Next");
        var secondBack = GetButton(second, "Back");
        await secondNext.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await secondBack.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.True(await secondBack.IsDisabledAsync());

        await firstNext.ClickAsync();
        await Assertions.Expect(first.GetByText("Step 2 / 8", new LocatorGetByTextOptions { Exact = true })).ToBeVisibleAsync();
        Assert.False(await firstBack.IsDisabledAsync());
        Assert.True(await secondBack.IsDisabledAsync());

        await firstBack.ClickAsync();
        Assert.True(await firstBack.IsDisabledAsync());
        Assert.True(
            await first.GetByText("On /Reactivity, the sidebar loads when it becomes visible.", new LocatorGetByTextOptions
            {
                Exact = false
            }).CountAsync() > 0,
            "The Sidebar view description should be visible after Start, Next, and Back.");

        for (var transition = 0; transition < 5; transition++)
        {
            await firstNext.ClickAsync();
        }

        var noteStep = first.Locator(".likec4-edge-label__text").Filter(new LocatorFilterOptions
        {
            HasTextString = "Wrap _Sidebar with RazorWireBridge.Frame"
        });
        await noteStep.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 10_000
        });
        await OpenSequenceNoteAsync(first, noteStep);
        Assert.True(await first.GetByText(
            "The _Sidebar partial invokes the Counter view component",
            new LocatorGetByTextOptions { Exact = false }).IsVisibleAsync());

        await secondNext.ClickAsync();
        Assert.False(await secondBack.IsDisabledAsync());
        Assert.False(await firstBack.IsDisabledAsync());

        await secondBack.ClickAsync();
        Assert.False(await firstBack.IsDisabledAsync());
        Assert.True(await secondBack.IsDisabledAsync());
    }

    private static async Task ExerciseDiagramControlsAsync(ILocator mount)
    {
        await GetButton(mount, "Fit View").ClickAsync();
        await GetButton(mount, "Zoom In").ClickAsync();
        await GetButton(mount, "Zoom Out").ClickAsync();
    }

    private static async Task OpenSequenceNoteAsync(ILocator mount, ILocator noteStep)
    {
        var note = mount.GetByText("The _Sidebar partial invokes the Counter view component", new LocatorGetByTextOptions
        {
            Exact = false
        });
        if (await note.CountAsync() == 0 || !await note.First.IsVisibleAsync())
        {
            await noteStep.HoverAsync();
            var detailsButton = GetInteractiveButton(mount, "Open details");
            await detailsButton.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = 10_000
            });
            Assert.Equal(1, await detailsButton.CountAsync());
            Assert.False(await detailsButton.IsDisabledAsync());
            await detailsButton.ClickAsync();
        }
    }

    private static ILocator GetInteractiveButton(ILocator mount, string accessibleName) =>
        mount.Locator($"button[aria-label='{accessibleName}']:not([inert]):not([tabindex='-1'])");

    private static ILocator GetButton(ILocator mount, string accessibleName) =>
        mount.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = accessibleName, Exact = true });

    private static ILocator GetVariantLabel(ILocator mount, string accessibleName) =>
        mount.Locator("label").Filter(new LocatorFilterOptions
        {
            HasTextRegex = new Regex($"^{Regex.Escape(accessibleName)}$")
        });

    private static async Task RestrictRequestsToLoopbackAsync(
        IBrowserContext context,
        int allowedPort,
        ConcurrentQueue<string> externalRequests)
    {
        await context.RouteAsync("**/*", async route =>
        {
            if (Uri.TryCreate(route.Request.Url, UriKind.Absolute, out var requestUri)
                && requestUri.IsLoopback
                && requestUri.Port == allowedPort)
            {
                await route.ContinueAsync();
                return;
            }

            externalRequests.Enqueue(route.Request.Url);
            await route.AbortAsync();
        });
    }

    private static string ResolveCanonicalArtifactPath(string routeManifestPath, string sourcePath)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(routeManifestPath));
        var entries = manifest.RootElement.GetProperty("entries").EnumerateArray();
        foreach (var entry in entries)
        {
            if (string.Equals(entry.GetProperty("sourcePath").GetString(), sourcePath, StringComparison.Ordinal))
            {
                var artifact = entry.GetProperty("canonicalArtifactPath").GetString();
                if (!string.IsNullOrWhiteSpace(artifact) && !Path.IsPathRooted(artifact)
                    && artifact.Split('/').All(segment => segment is not ("." or "..")))
                {
                    return artifact;
                }

                throw new InvalidDataException($"The route manifest has an unsafe canonical artifact for {sourcePath}.");
            }
        }

        throw new InvalidDataException($"The route manifest has no canonical page for {sourcePath}.");
    }

    private static string ReadPackageVersion(string consumerDirectory)
    {
        var propsPath = TestPathUtils.PathUnder(consumerDirectory, "Directory.Build.props");
        var document = XDocument.Load(propsPath);
        var version = document.Root?.Element("PropertyGroup")?.Element("AppSurfacePackageVersion")?.Value;
        if (string.IsNullOrWhiteSpace(version))
        {
            throw new InvalidDataException($"The isolated consumer has no package version in {propsPath}.");
        }

        return version;
    }

    private sealed class PackagedConsumerHost : IAsyncDisposable
    {
        private const string ListeningAddressPrefix = "Now listening on: ";
        private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);
        private CliWrapProcessLease _process = null!;
        private readonly StringBuilder _output = new();
        private readonly object _outputLock = new();
        private readonly TaskCompletionSource<string> _boundBaseUrl = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal string BaseUrl { get; private set; } = string.Empty;

        internal string DocumentUrl { get; private set; } = string.Empty;

        internal int Port => new Uri(BaseUrl).Port;

        internal static async Task<PackagedConsumerHost> StartAsync(string consumerDirectory)
        {
            var root = Path.GetFullPath(consumerDirectory);
            var applicationPath = TestPathUtils.PathUnder(root, "bin", "Release", "net10.0", "Consumer.dll");
            if (!File.Exists(applicationPath))
            {
                throw new FileNotFoundException(
                    $"The package-only proof build was not found at '{applicationPath}'. Run the package proof before this browser test.",
                    applicationPath);
            }

            var host = new PackagedConsumerHost();
            host._process = CliWrapProcessLease.Start(global::CliWrap.Cli.Wrap("dotnet")
                .WithArguments(new[] { applicationPath, "--urls", "http://127.0.0.1:0" })
                .WithWorkingDirectory(root)
                .WithValidation(CommandResultValidation.None)
                .WithStandardOutputPipe(PipeTarget.ToDelegate(host.AppendOutput))
                .WithStandardErrorPipe(PipeTarget.ToDelegate(host.AppendOutput)));

            try
            {
                await host.WaitForDocumentAsync();
                return host;
            }
            catch
            {
                var completion = host._process.Completion;
                try
                {
                    await host.DisposeAsync();
                }
                catch when (completion.IsFaulted)
                {
                    // The startup failure already includes the command fault and captured output.
                }

                throw;
            }
        }

        public ValueTask DisposeAsync() => _process.DisposeAsync();

        private async Task WaitForDocumentAsync()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var stopwatch = Stopwatch.StartNew();

            while (stopwatch.Elapsed < StartupTimeout)
            {
                if (_process.Completion.IsCompleted)
                {
                    CliWrap.CommandResult result;
                    try
                    {
                        result = await _process.Completion;
                    }
                    catch (Exception exception)
                    {
                        throw new InvalidOperationException(
                            $"The package-only consumer process failed.{Environment.NewLine}{GetOutput()}", exception);
                    }

                    throw new InvalidOperationException(
                        $"The package-only consumer exited with code {result.ExitCode}.{Environment.NewLine}{GetOutput()}");
                }

                if (_boundBaseUrl.Task.IsCompletedSuccessfully)
                {
                    BaseUrl = await _boundBaseUrl.Task;
                    DocumentUrl = new Uri(new Uri(BaseUrl), "/docs/architecture").AbsoluteUri;

                    try
                    {
                        using var response = await client.GetAsync(DocumentUrl);
                        if (response.StatusCode == HttpStatusCode.OK)
                        {
                            return;
                        }
                    }
                    catch (HttpRequestException)
                    {
                    }
                    catch (TaskCanceledException)
                    {
                    }
                }
                else if (_boundBaseUrl.Task.IsFaulted)
                {
                    await _boundBaseUrl.Task;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200));
            }

            throw new TimeoutException(
                $"The package-only consumer did not bind and serve its Docs route within {StartupTimeout.TotalSeconds:F0} seconds."
                + $"{Environment.NewLine}{GetOutput()}");
        }

        private void AppendOutput(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (_outputLock)
            {
                _output.AppendLine(line);
            }

            var trimmedLine = line.TrimStart();
            if (trimmedLine.StartsWith(ListeningAddressPrefix, StringComparison.Ordinal))
            {
                var address = trimmedLine[ListeningAddressPrefix.Length..];
                try
                {
                    _boundBaseUrl.TrySetResult(AppSurfaceDocsInProcessHost.ResolveBoundBaseUrl([address]));
                }
                catch (InvalidOperationException exception)
                {
                    _boundBaseUrl.TrySetException(exception);
                }
            }
        }

        private string GetOutput()
        {
            lock (_outputLock)
            {
                return _output.ToString();
            }
        }
    }
}
