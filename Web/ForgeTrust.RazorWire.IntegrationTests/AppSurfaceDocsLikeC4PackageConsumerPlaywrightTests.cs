using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Playwright;

namespace ForgeTrust.RazorWire.IntegrationTests;

[Collection(RazorWireIntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AppSurfaceDocsLikeC4PackageConsumerPlaywrightTests
{
    private const string ConsumerDirectoryVariable = "APPSURFACE_DOCS_LIKEC4_CONSUMER_DIRECTORY";
    private const string ExportDirectoryVariable = "APPSURFACE_DOCS_LIKEC4_EXPORT_DIRECTORY";
    private const string PayloadAttribute = "data-appsurfacedocs-fence-payload";
    private readonly RazorWireMvcPlaywrightFixture _fixture;

    public AppSurfaceDocsLikeC4PackageConsumerPlaywrightTests(RazorWireMvcPlaywrightFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task PackedConsumer_RendersLiveAndPrefixedStaticDiagramsWithoutExternalRequests()
    {
        var consumerDirectory = Environment.GetEnvironmentVariable(ConsumerDirectoryVariable);
        var exportDirectory = Environment.GetEnvironmentVariable(ExportDirectoryVariable);
        Skip.If(
            string.IsNullOrWhiteSpace(consumerDirectory) || string.IsNullOrWhiteSpace(exportDirectory),
            $"Set {ConsumerDirectoryVariable} and {ExportDirectoryVariable} to the package proof outputs to run this browser check.");

        await using var host = await PackagedConsumerHost.StartAsync(consumerDirectory!);
        var liveRequests = new ConcurrentQueue<string>();
        var liveErrors = new ConcurrentQueue<string>();
        await using (var context = await _fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ReducedMotion = ReducedMotion.NoPreference,
            ViewportSize = new ViewportSize { Width = 1440, Height = 1000 }
        }))
        {
            await RestrictRequestsToLoopbackAsync(context, host.Port, liveRequests);
            var page = await context.NewPageAsync();
            page.PageError += (_, error) => liveErrors.Enqueue(error);

            var response = await page.GotoAsync(host.DocumentUrl, new PageGotoOptions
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
            await sidebar.GetByText("Diagram", new LocatorGetByTextOptions { Exact = true }).ClickAsync();
            Assert.True(await diagramVariant.IsCheckedAsync());
            await ExerciseDiagramControlsAsync(sidebar);
            await OpenNodeDetailsAsync(sidebar, "Browser tab");
            await GetInteractiveButton(sidebar, "show description").ClickAsync();
            Assert.True(await sidebar.GetByText(
                "The /Reactivity page contains a sidebar with a counter and a shared chat feed.",
                new LocatorGetByTextOptions { Exact = true }).CountAsync() > 0);
            await sidebar.GetByText("Sequence", new LocatorGetByTextOptions { Exact = true }).ClickAsync();
            Assert.True(await sequenceVariant.IsCheckedAsync());

            await AssertSequenceInstancesAreIndependentAsync(sidebar, counter);

            Assert.Empty(liveRequests);
            Assert.Empty(liveErrors);
        }

        var routeManifestPath = TestPathUtils.PathUnder(exportDirectory!, ".appsurface-docs-route-manifest.json");
        var canonicalArtifactPath = ResolveCanonicalArtifactPath(routeManifestPath, "architecture.md");
        var staticDocumentPath = TestPathUtils.PathUnder(exportDirectory!, canonicalArtifactPath.Split('/'));
        Assert.True(File.Exists(staticDocumentPath), $"The canonical static page was not found at {staticDocumentPath}.");
        var packageVersion = ReadPackageVersion(consumerDirectory!);
        var staticPrefix = $"/product/docs/releases/{packageVersion}";
        Assert.StartsWith(staticPrefix + "/docs/", "/" + canonicalArtifactPath.TrimStart('/'), StringComparison.Ordinal);

        await using var staticHost = await AppSurfaceDocsVersionSwitchStaticHost.StartAsync(exportDirectory!);
        var staticRequests = new ConcurrentQueue<string>();
        var staticErrors = new ConcurrentQueue<string>();
        await using var staticContext = await _fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ReducedMotion = ReducedMotion.Reduce,
            ViewportSize = new ViewportSize { Width = 1440, Height = 1000 }
        });
        await RestrictRequestsToLoopbackAsync(staticContext, new Uri(staticHost.BaseUrl).Port, staticRequests);
        var staticPage = await staticContext.NewPageAsync();
        staticPage.PageError += (_, error) => staticErrors.Enqueue(error);
        var staticDocumentUrl = new Uri(new Uri(staticHost.BaseUrl), "/" + canonicalArtifactPath.TrimStart('/')).AbsoluteUri;
        var staticResponse = await staticPage.GotoAsync(staticDocumentUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = 60_000
        });
        Assert.NotNull(staticResponse);
        Assert.Equal((int)HttpStatusCode.OK, staticResponse.Status);

        var staticMounts = GetPayloadMounts(staticPage);
        var staticSidebar = await FindPayloadMountAsync(staticMounts, "sidebar");
        var staticCounter = await FindPayloadMountAsync(staticMounts, "counter");
        var overview = await FindPayloadMountAsync(staticMounts, "package_overview");
        await WaitForDiagramAsync(staticSidebar);
        await WaitForDiagramAsync(staticCounter);

        var staticDiagramVariant = staticSidebar.GetByRole(AriaRole.Radio, new LocatorGetByRoleOptions
        {
            Name = "Diagram",
            Exact = true
        });
        var staticSequenceVariant = staticSidebar.GetByRole(AriaRole.Radio, new LocatorGetByRoleOptions
        {
            Name = "Sequence",
            Exact = true
        });
        Assert.True(await staticSequenceVariant.IsCheckedAsync());
        await staticSidebar.GetByText("Diagram", new LocatorGetByTextOptions { Exact = true }).ClickAsync();
        Assert.True(await staticDiagramVariant.IsCheckedAsync());
        await ExerciseDiagramControlsAsync(staticSidebar);
        await staticSidebar.GetByText("Sequence", new LocatorGetByTextOptions { Exact = true }).ClickAsync();
        Assert.True(await staticSequenceVariant.IsCheckedAsync());
        await AssertSequenceInstancesAreIndependentAsync(staticSidebar, staticCounter);

        var moduleScripts = staticPage.Locator(
            "script[type='module'][data-appsurfacedocs-fence-provider='likec4'][data-appsurfacedocs-fence-asset]");
        Assert.True(await moduleScripts.CountAsync() > 0);
        for (var index = 0; index < await moduleScripts.CountAsync(); index++)
        {
            var source = await moduleScripts.Nth(index).GetAttributeAsync("src");
            Assert.StartsWith(staticPrefix + "/docs/_fence-assets/likec4/", source, StringComparison.Ordinal);
        }

        await WaitForDiagramAsync(overview);
        await overview.GetByText("ASP.NET Core MVC", new LocatorGetByTextOptions
        {
            Exact = false
        }).ClickAsync();
        await overview.GetByText("Docs host", new LocatorGetByTextOptions
        {
            Exact = true
        }).WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 30_000 });
        await overview.GetByText("Package consumer", new LocatorGetByTextOptions
        {
            Exact = true
        }).WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 30_000 });
        Assert.Empty(staticRequests);
        Assert.Empty(staticErrors);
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

        await secondStart.ClickAsync();
        var secondNext = GetButton(second, "Next");
        var secondBack = GetButton(second, "Back");
        await secondNext.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await secondBack.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.True(await secondBack.IsDisabledAsync());

        await firstNext.ClickAsync();
        Assert.False(await firstBack.IsDisabledAsync());
        Assert.True(await secondBack.IsDisabledAsync());

        await firstBack.ClickAsync();
        Assert.True(await firstBack.IsDisabledAsync());
        await secondNext.ClickAsync();
        Assert.False(await secondBack.IsDisabledAsync());
        Assert.True(await firstBack.IsDisabledAsync());

        await secondBack.ClickAsync();
        Assert.True(await firstBack.IsDisabledAsync());
        Assert.True(await secondBack.IsDisabledAsync());
    }

    private static async Task ExerciseDiagramControlsAsync(ILocator mount)
    {
        await GetButton(mount, "Fit View").ClickAsync();
        await GetButton(mount, "Zoom In").ClickAsync();
        await GetButton(mount, "Zoom Out").ClickAsync();
    }

    private static async Task OpenNodeDetailsAsync(ILocator mount, string nodeName)
    {
        var nodeTitle = mount.GetByText(nodeName, new LocatorGetByTextOptions { Exact = true });
        await nodeTitle.Locator(
            "xpath=ancestor::div[contains(concat(' ', normalize-space(@class), ' '), ' likec4-element-node ')]").HoverAsync();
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

    private static ILocator GetInteractiveButton(ILocator mount, string accessibleName) =>
        mount.Locator($"button[aria-label='{accessibleName}']:not([inert]):not([tabindex='-1'])");

    private static ILocator GetButton(ILocator mount, string accessibleName) =>
        mount.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = accessibleName, Exact = true });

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
        private readonly Process _process;
        private readonly StringBuilder _output = new();
        private readonly object _outputLock = new();
        private readonly TaskCompletionSource<string> _boundBaseUrl = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private PackagedConsumerHost(Process process)
        {
            _process = process;
        }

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

            var startInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add(applicationPath);
            startInfo.ArgumentList.Add("--urls");
            startInfo.ArgumentList.Add("http://127.0.0.1:0");

            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            var host = new PackagedConsumerHost(process);
            process.OutputDataReceived += (_, eventArgs) => host.AppendOutput(eventArgs.Data);
            process.ErrorDataReceived += (_, eventArgs) => host.AppendOutput(eventArgs.Data);

            if (!process.Start())
            {
                throw new InvalidOperationException("The package-only consumer process could not be started.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await host.WaitForDocumentAsync();
                return host;
            }
            catch
            {
                await host.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_process.HasExited)
                {
                    try
                    {
                        _process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException) when (_process.HasExited)
                    {
                    }
                }

                await _process.WaitForExitAsync();
            }
            finally
            {
                _process.Dispose();
            }
        }

        private async Task WaitForDocumentAsync()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var stopwatch = Stopwatch.StartNew();

            while (stopwatch.Elapsed < StartupTimeout)
            {
                if (_process.HasExited)
                {
                    throw new InvalidOperationException(
                        $"The package-only consumer exited with code {_process.ExitCode}.{Environment.NewLine}{GetOutput()}");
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
