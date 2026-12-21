using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Testing;
using ForgeTrust.RazorWire.Cli;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Cli.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CardBrowserTestCollection
{
    public const string Name = "CardBrowser process lifetime";
}

[Collection(CardBrowserTestCollection.Name)]
public sealed class CardBrowserTests
{
    [Fact]
    public void Discover_prefers_valid_explicit_path_and_rejects_an_invalid_override()
    {
        using var directory = new TemporaryDirectory();
        var executable = CreateExecutable(directory.Path, "explicit-browser");
        var fallback = CreateExecutable(directory.Path, "fallback-browser");

        Assert.Equal(
            Path.GetFullPath(executable),
            CardBrowser.Discover(executable, fallback, [fallback]));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CardBrowser.Discover(TestPathUtils.PathUnder(directory.Path, "missing-browser"), fallback, [fallback]));

        Assert.Contains("RWEXPORT-CARD-001", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Discover_ignores_a_blank_environment_override_and_uses_candidates(string? environment)
    {
        using var directory = new TemporaryDirectory();
        var candidate = CreateExecutable(directory.Path, "candidate-browser");

        Assert.Equal(Path.GetFullPath(candidate), CardBrowser.Discover(null, environment, [candidate]));
    }

    [Fact]
    public void Discover_skips_a_file_without_execute_permission_on_unix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = new TemporaryDirectory();
        var unavailable = CreateExecutable(directory.Path, "disabled");
        var fallback = CreateExecutable(directory.Path, "available");
        File.SetUnixFileMode(unavailable, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal(fallback, CardBrowser.Discover(null, null, [unavailable, fallback]));
    }

    [Fact]
    public void Discover_uses_a_valid_environment_override_before_candidates()
    {
        using var directory = new TemporaryDirectory();
        var environmentBrowser = CreateExecutable(directory.Path, "environment-browser");
        var candidate = CreateExecutable(directory.Path, "candidate-browser");

        Assert.Equal(
            Path.GetFullPath(environmentBrowser),
            CardBrowser.Discover(null, environmentBrowser, [candidate]));
    }

    [Fact]
    public void Discover_reports_when_environment_and_candidates_have_no_browser()
    {
        using var directory = new TemporaryDirectory();
        var invalidEnvironment = TestPathUtils.PathUnder(directory.Path, "missing-browser");

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CardBrowser.Discover(null, invalidEnvironment, []));

        Assert.Contains("RWEXPORT-CARD-001", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(OperatingSystems))]
    public void Candidates_places_path_entries_after_platform_defaults(OSPlatform platform)
    {
        using var directory = new TemporaryDirectory();
        var pathDirectory = TestPathUtils.PathUnder(directory.Path, "bin");
        Directory.CreateDirectory(pathDirectory);
        foreach (var name in BrowserCommandNames)
        {
            CreateExecutable(pathDirectory, name);
        }

        var candidates = CardBrowser.Candidates(platform, pathDirectory).ToArray();
        var firstPathCandidateIndex = Array.FindIndex(
            candidates,
            candidate => IsSameOrUnder(pathDirectory, candidate));

        Assert.True(firstPathCandidateIndex >= 0, $"No PATH candidate was returned. Candidates: {string.Join(", ", candidates)}");
        Assert.All(candidates.Take(firstPathCandidateIndex), candidate => Assert.False(IsSameOrUnder(pathDirectory, candidate)));
        Assert.All(candidates.Skip(firstPathCandidateIndex), candidate => Assert.True(IsSameOrUnder(pathDirectory, candidate)));
    }

    public static IEnumerable<object[]> OperatingSystems =>
    [
        [OSPlatform.Windows],
        [OSPlatform.Linux],
        [OSPlatform.OSX]
    ];

    [Fact]
    public void Endpoint_accepts_a_valid_devtools_active_port_record()
    {
        const int port = 9_876;
        var browserId = Guid.NewGuid();

        var endpoint = CardBrowser.Endpoint([port.ToString(System.Globalization.CultureInfo.InvariantCulture), $"/devtools/browser/{browserId:D}"]);

        Assert.NotNull(endpoint);
        Assert.Equal("ws", endpoint.Scheme);
        Assert.Equal("127.0.0.1", endpoint.Host);
        Assert.Equal(port, endpoint.Port);
        Assert.Equal($"/devtools/browser/{browserId:D}", endpoint.AbsolutePath);
    }

    [Theory]
    [MemberData(nameof(InvalidEndpointRecords))]
    public void Endpoint_rejects_malformed_devtools_active_port_records(string[] lines)
    {
        Assert.Null(CardBrowser.Endpoint(lines));
    }

    public static IEnumerable<object[]> InvalidEndpointRecords =>
    [
        new object[] { Array.Empty<string>() },
        new object[] { new[] { "not-a-port", "/devtools/browser/9c8d0ae3-a85c-4c7c-9311-1a0e69421419" } },
        new object[] { new[] { "0", "/devtools/browser/9c8d0ae3-a85c-4c7c-9311-1a0e69421419" } },
        new object[] { new[] { "65536", "/devtools/browser/9c8d0ae3-a85c-4c7c-9311-1a0e69421419" } },
        new object[] { new[] { "9222", "devtools/browser/9c8d0ae3-a85c-4c7c-9311-1a0e69421419" } },
        new object[] { new[] { "9222", "/devtools/page/9c8d0ae3-a85c-4c7c-9311-1a0e69421419" } },
        new object[] { new[] { "9222", "/devtools/browser/not-a-guid" } },
        new object[] { new[] { "9222", "/devtools/browser/9c8d0ae3-a85c-4c7c-9311-1a0e69421419/extra" } },
        new object[] { new[] { "9222", "/devtools/browser/../browser/9c8d0ae3-a85c-4c7c-9311-1a0e69421419" } }
    ];

    [Theory]
    [InlineData("navigation-refused", "Card navigation failed")]
    [InlineData("asset-failure", "Card asset failed to load")]
    [InlineData("pending-navigation", "Card asset failed to load")]
    [InlineData("cleanup-only", "Context already closed")]
    [InlineData("wrong-loader", "different document")]
    [InlineData("second-navigation", "navigation changed")]
    public async Task Failed_context_cleanup_preserves_the_original_capture_error(string scenario, string expected)
    {
        var loadsDocument = scenario is "cleanup-only" or "wrong-loader" or "second-navigation";
        var socket = new FakeWebSocket();
        await using var browser = new CardBrowser(socket);
        using var client = new HttpClient();
        var resources = new CardResources(new Uri("https://app.test"), client);
        var capture = new CardCapture(browser, resources, new ExportCardJob("/card", "/og.png", 1200, 630), NullLogger.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var render = capture.RunAsync([], timeout.Token);
        var screenshotTaken = false;
        CancellationToken navigationWrite = default;
        while (true)
        {
            var command = await socket.ReadSentAsync();
            var id = command.GetProperty("id").GetInt64();
            var method = command.GetProperty("method").GetString();
            if (method == "Target.disposeBrowserContext")
            {
                Assert.Equal("ctx", command.GetProperty("params").GetProperty("browserContextId").GetString());
                await socket.RespondErrorAsync(id, -32000, "Context already closed");
                break;
            }

            var expression = method == "Runtime.evaluate"
                ? command.GetProperty("params").GetProperty("expression").GetString()!
                : string.Empty;
            object result = method switch
            {
                "Target.createBrowserContext" => new { browserContextId = "ctx" },
                "Target.createTarget" => new { targetId = "target" },
                "Target.attachToTarget" => new { sessionId = "session" },
                "Page.navigate" when scenario == "navigation-refused" => new { errorText = "navigation refused" },
                "Page.navigate" => new { frameId = "main", loaderId = scenario == "wrong-loader" ? "other" : "requested" },
                "DOMSnapshot.captureSnapshot" => new { documents = new[] { new { nodes = new { } } } },
                "Runtime.evaluate" when command.GetProperty("params").TryGetProperty("awaitPromise", out _) => new { result = new { value = true } },
                "Runtime.evaluate" when expression == CardCaptureScripts.EmbeddedImages
                    => new { result = new { value = Array.Empty<string>() } },
                "Runtime.evaluate" => new { result = new { value = false } },
                "Page.captureScreenshot" => new { data = Convert.ToBase64String(new byte[] { 1, 2, 3 }) },
                _ => new { }
            };
            if (method == "Page.navigate" && scenario == "pending-navigation")
            {
                // Fail the asset before the navigation reply. Stopping the reply wait must
                // leave the socket write under the original render deadline.
                navigationWrite = socket.LastWriteToken;
            }
            else
            {
                await socket.RespondAsync(id, result);
            }

            if (method == "Page.navigate" && scenario is "asset-failure" or "pending-navigation")
            {
                await socket.EmitAsync(new { sessionId = "session", method = "Page.frameResized" });
                await socket.EmitAsync(new
                {
                    sessionId = "session",
                    method = "Network.loadingFailed",
                    @params = new { type = "Font", errorText = "missing font" }
                });
            }
            else if (method == "Page.navigate" && loadsDocument)
            {
                async Task Request(string loaderId) => await socket.EmitAsync(new
                {
                    sessionId = "session",
                    method = "Network.requestWillBeSent",
                    @params = new { type = "Document", frameId = "main", loaderId }
                });
                async Task Load(string loaderId) => await socket.EmitAsync(new
                {
                    sessionId = "session",
                    method = "Page.lifecycleEvent",
                    @params = new { name = "load", frameId = "main", loaderId }
                });
                await Load("about-blank");
                await Request("requested");
                await Load("about-blank");
                if (scenario == "second-navigation")
                {
                    await Request("replacement");
                }
                else
                {
                    await Load("requested");
                }
            }
            else if (loadsDocument && expression is CardCaptureScripts.Ready or CardCaptureScripts.Captured)
            {
                var checkpoint = command.GetProperty("params").TryGetProperty("awaitPromise", out _) ? "ready" : "captured";
                await socket.EmitAsync(new
                {
                    sessionId = "session",
                    method = "Runtime.bindingCalled",
                    @params = new { name = "__appSurfaceCardCheckpoint", payload = checkpoint }
                });
            }
            else if (method == "Page.captureScreenshot")
            {
                screenshotTaken = true;
            }
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => render);
        Assert.Contains(expected, error.Message);
        Assert.Equal(scenario == "cleanup-only", screenshotTaken);
        if (scenario == "pending-navigation")
        {
            Assert.False(navigationWrite.IsCancellationRequested);
            await timeout.CancelAsync();
            Assert.True(navigationWrite.IsCancellationRequested);
        }
    }

    [Theory]
    [InlineData("blocked-style", "Embedded data stylesheets")]
    [InlineData("ready-false", "Card readiness failed")]
    [InlineData("ready-exception", "Card readiness failed")]
    [InlineData("shadow-open", "author shadow trees")]
    [InlineData("shadow-closed", "author shadow trees")]
    [InlineData("audit-exception", "Could not audit embedded card images")]
    [InlineData("audit-missing", "Could not audit embedded card images")]
    [InlineData("audit-not-array", "Could not audit embedded card images")]
    [InlineData("decode-false", "Card image failed to decode: embedded image")]
    [InlineData("decode-exception", "Card image failed to decode: embedded image")]
    [InlineData("decode-missing", "Card image failed to decode: embedded image")]
    [InlineData("late-Font", "asset started loading after layout settled")]
    [InlineData("late-Image", "asset started loading after layout settled")]
    [InlineData("late-Stylesheet", "asset started loading after layout settled")]
    public async Task Capture_rejects_unverifiable_readiness_images_and_late_assets(string scenario, string expected)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunCaptureScriptAsync(scenario));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plain", true, 0, 0)]
    [InlineData("shadow-user-agent", true, 0, 0)]
    [InlineData("embedded-valid", false, 1, 0)]
    [InlineData("same-input", true, 0, 2)]
    [InlineData("changed-input", false, 0, 2)]
    public async Task Capture_accepts_audited_inputs_and_tracks_cacheability(
        string scenario, bool cacheable, int decoderCalls, int resourceRequests)
    {
        var result = await RunCaptureScriptAsync(scenario);

        Assert.Equal(new byte[] { 1, 2, 3 }, result.Png);
        Assert.Equal(cacheable, result.Cacheable);
        Assert.Equal(decoderCalls, result.DecoderCalls);
        Assert.Equal(resourceRequests, result.ResourceRequests);
    }

    private const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    // Replies and events share the same socket so their order matches the CDP stream.
    private static async Task<(byte[] Png, bool Cacheable, int DecoderCalls, int ResourceRequests)> RunCaptureScriptAsync(string scenario)
    {
        var socket = new FakeWebSocket();
        await using var browser = new CardBrowser(socket);
        var handler = new ScriptedCardHandler(scenario == "changed-input");
        using var client = new HttpClient(handler);
        var resources = new CardResources(new Uri("https://app.test"), client);
        var capture = new CardCapture(browser, resources, new ExportCardJob("/card", "/og.png", 1200, 630), NullLogger.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var render = capture.RunAsync([], timeout.Token);
        var decoderCalls = 0;

        Task Event(string method, object data) => socket.EmitAsync(new { sessionId = "session", method, @params = data });
        Task Checkpoint(string payload) => Event("Runtime.bindingCalled", new { name = "__appSurfaceCardCheckpoint", payload });

        while (true)
        {
            var command = await socket.ReadSentAsync();
            var id = command.GetProperty("id").GetInt64();
            var method = command.GetProperty("method").GetString();
            var parameters = command.GetProperty("params");
            var session = command.TryGetProperty("sessionId", out var sessionId) ? sessionId.GetString() : null;
            var expression = method == "Runtime.evaluate" ? parameters.GetProperty("expression").GetString()! : "";
            var isReady = expression == CardCaptureScripts.Ready && session == "session" && parameters.TryGetProperty("awaitPromise", out _);
            var isDecoder = method == "Runtime.evaluate" && session == "decoder";
            if (isDecoder)
            {
                decoderCalls++;
            }

            object result = method switch
            {
                "Target.createBrowserContext" => new { browserContextId = "ctx" },
                "Target.createTarget" => new { targetId = parameters.TryGetProperty("background", out _) ? "decoder-target" : "page-target" },
                "Target.attachToTarget" => new { sessionId = parameters.GetProperty("targetId").GetString() == "decoder-target" ? "decoder" : "session" },
                "Page.navigate" => new { frameId = "main", loaderId = "requested" },
                "DOMSnapshot.captureSnapshot" when scenario.StartsWith("shadow-", StringComparison.Ordinal)
                    => new { documents = new[] { new { nodes = new { shadowRootType = new { value = new[] { 0 } } } } }, strings = new[] { scenario[7..] } },
                "DOMSnapshot.captureSnapshot" => new { documents = new[] { new { nodes = new { } } } },
                "DOM.getDocument" => new { root = new { nodeId = 1, childNodeCount = 0 } },
                "Runtime.evaluate" when isReady && scenario == "ready-exception" => new { exceptionDetails = new { text = "decode failed" } },
                "Runtime.evaluate" when isReady => new { result = new { value = scenario != "ready-false" } },
                "Runtime.evaluate" when isDecoder && scenario == "decode-exception" => new { exceptionDetails = new { text = "decode failed" } },
                "Runtime.evaluate" when isDecoder && scenario == "decode-missing" => new { result = new { type = "undefined" } },
                "Runtime.evaluate" when isDecoder => new { result = new { value = scenario != "decode-false" } },
                "Runtime.evaluate" when expression == CardCaptureScripts.EmbeddedImages => scenario switch
                {
                    "audit-exception" => new { exceptionDetails = new { text = "audit failed" } },
                    "audit-missing" => new { result = new { type = "undefined" } },
                    "audit-not-array" => new { result = new { value = "invalid" } },
                    "embedded-valid" => new { result = new { value = new[] { $"data:image/png;base64,{Pixel}", $"data:image/png;base64,{Pixel}#fragment" } } },
                    "decode-false" or "decode-exception" or "decode-missing" => new { result = new { value = new[] { $"data:image/png;base64,{Pixel}" } } },
                    _ => new { result = new { value = Array.Empty<string>() } }
                },
                "Runtime.evaluate" when expression == CardCaptureScripts.PortableFonts
                    => new { result = new { value = true } },
                "Page.captureScreenshot" => new { data = Convert.ToBase64String(new byte[] { 1, 2, 3 }) },
                _ => new { }
            };
            await socket.RespondAsync(id, result);

            if (method == "Target.disposeBrowserContext")
            {
                break;
            }

            if (method == "Page.navigate")
            {
                if (scenario == "blocked-style")
                {
                    await Checkpoint("blocked-style");
                    continue;
                }

                // Events from other sessions and unrelated requests must be ignored.
                await socket.EmitAsync(new { method = "Page.loadEventFired" });
                await socket.EmitAsync(new { sessionId = "other", method = "Runtime.bindingCalled" });
                await Event("Network.requestWillBeSent", new { requestId = "untyped" });
                await Event("Network.requestWillBeSent", new { type = "Script", requestId = "script" });
                await Event("Network.requestWillBeSent", new { type = "Document", frameId = "main", loaderId = "requested" });
                foreach (var type in new[] { "Font", "Image", "Stylesheet" })
                {
                    await Event("Network.requestWillBeSent", new { type, requestId = type });
                    if (type != "Image")
                    {
                        await Event("Network.loadingFinished", new { requestId = type });
                    }
                }

                if (scenario is "same-input" or "changed-input")
                {
                    foreach (var requestId in new[] { "first", "second" })
                    {
                        await Event("Fetch.requestPaused", new { requestId, resourceType = "Stylesheet", request = new { url = "https://app.test/asset.css" } });
                    }
                }

                await Event("Page.lifecycleEvent", new { name = "load", frameId = "main", loaderId = "requested" });
            }
            else if (isReady && scenario is not ("ready-false" or "ready-exception"))
            {
                await Checkpoint("ready");
                // Layout settles only after the outstanding image finishes.
                await Event("Network.loadingFinished", new { requestId = "Image" });
                if (scenario.StartsWith("late-", StringComparison.Ordinal))
                {
                    await Event("Network.requestWillBeSent", new { type = scenario[5..], requestId = "late" });
                }
            }
            else if (method == "Runtime.evaluate" && expression == CardCaptureScripts.Captured)
            {
                await Checkpoint("captured");
            }
        }

        var resultCapture = await render;
        return (resultCapture.Png, resultCapture.Cacheable, decoderCalls, handler.Requests);
    }

    private sealed class ScriptedCardHandler(bool changeContent) : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/asset.css", request.RequestUri!.AbsolutePath);
            Requests++;
            var css = changeContent && Requests > 1 ? "body { color: blue }" : "body { color: red }";
            return Task.FromResult(CreateCssResponse(css));
        }

        /// <summary>Transfers the response and its content to the HTTP caller for disposal.</summary>
        private static HttpResponseMessage CreateCssResponse(string css)
            => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(css, Encoding.UTF8, "text/css")
            };
    }

    [Fact]
    public async Task SendAsync_correlates_out_of_order_responses_and_preserves_session_parameters()
    {
        var socket = new FakeWebSocket();
        await using var browser = new CardBrowser(socket);
        var requests = Enumerable.Range(1, 3)
            .Select(index => browser.SendAsync(
                $"Test.command{index}",
                new { value = index },
                $"session-{index}",
                CancellationToken.None))
            .ToArray();

        var sentMessages = new List<JsonElement>();
        for (var index = 0; index < requests.Length; index++)
        {
            sentMessages.Add(await socket.ReadSentAsync());
        }

        Assert.Equal(3, sentMessages.Select(static message => message.GetProperty("id").GetInt64()).Distinct().Count());
        sentMessages.Reverse();
        foreach (var sent in sentMessages)
        {
            var sessionId = sent.GetProperty("sessionId").GetString();
            var value = sent.GetProperty("params").GetProperty("value").GetInt32();
            Assert.Equal($"session-{value}", sessionId);
            await socket.RespondAsync(sent.GetProperty("id").GetInt64(), new
            {
                method = sent.GetProperty("method").GetString(),
                sessionId
            });
        }

        var results = await Task.WhenAll(requests);
        Assert.Equal(3, results.Length);
        for (var i = 0; i < results.Length; i++)
        {
            Assert.Equal($"Test.command{i + 1}", results[i].GetProperty("method").GetString());
            Assert.Equal($"session-{i + 1}", results[i].GetProperty("sessionId").GetString());
        }
    }

    [Fact]
    public async Task Events_refuse_an_unbounded_backlog_without_blocking_the_socket_reader()
    {
        var socket = new FakeWebSocket();
        await using var browser = new CardBrowser(socket);
        for (var i = 0; i <= 4096; i++)
        {
            await socket.EmitAsync(new { method = "Page.loadEventFired" });
        }

        // A pending command must also settle when the reader rejects the overflowing event.
        var command = browser.SendAsync("Page.enable", new { }, null, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => command.WaitAsync(TimeSpan.FromSeconds(10)));
        while (browser.Events.TryRead(out _)) { }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => browser.Events.Completion);
        Assert.Contains("event limit", error.Message);
    }

    [Fact]
    public async Task Events_refuse_more_than_16_mib_of_pending_messages()
    {
        var socket = new FakeWebSocket();
        await using var browser = new CardBrowser(socket);
        var content = new string('x', 8 * 1024 * 1024);
        await socket.EmitAsync(new { method = "Test.event", content });
        await socket.EmitAsync(new { method = "Test.event", content });

        var command = browser.SendAsync("Page.enable", new { }, null, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => command.WaitAsync(TimeSpan.FromSeconds(10)));
        while (browser.Events.TryRead(out _)) { }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => browser.Events.Completion);
        Assert.Contains("16 MiB", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reading_events_releases_their_pending_byte_budget()
    {
        var socket = new FakeWebSocket();
        await using var browser = new CardBrowser(socket);
        var content = new string('x', 8 * 1024 * 1024);
        await socket.EmitAsync(new { method = "Test.first", content });
        var first = await browser.Events.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Test.first", first.GetProperty("method").GetString());

        await socket.EmitAsync(new { method = "Test.second", content });
        Assert.True(await browser.Events.WaitToReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(browser.Events.TryRead(out var second));
        Assert.Equal("Test.second", second.GetProperty("method").GetString());

        await socket.EmitAsync(new { method = "Test.third", content });
        var third = await browser.Events.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Test.third", third.GetProperty("method").GetString());

        var command = browser.SendAsync("Page.enable", new { }, null, CancellationToken.None);
        var request = await socket.ReadSentAsync();
        await socket.RespondAsync(request.GetProperty("id").GetInt64(), new { });
        await command.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Events_delivers_full_unsolicited_messages_including_session_id()
    {
        var socket = new FakeWebSocket();
        await using var browser = new CardBrowser(socket);
        await socket.EmitAsync(new
        {
            method = "Target.attachedToTarget",
            sessionId = "outer-session",
            @params = new { sessionId = "inner-session", waitingForDebugger = true }
        });

        Assert.True(await browser.Events.WaitToReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(browser.Events.CanCount);
        Assert.True(browser.Events.CanPeek);
        Assert.True(browser.Events.TryPeek(out var pending));
        Assert.Equal(1, browser.Events.Count);
        var message = await browser.Events.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(message, pending);
        Assert.Equal(0, browser.Events.Count);
        Assert.False(browser.Events.TryPeek(out _));

        Assert.Equal("Target.attachedToTarget", message.GetProperty("method").GetString());
        Assert.Equal("outer-session", message.GetProperty("sessionId").GetString());
        Assert.Equal("inner-session", message.GetProperty("params").GetProperty("sessionId").GetString());
        Assert.True(message.GetProperty("params").GetProperty("waitingForDebugger").GetBoolean());
    }

    [Fact]
    public async Task SendAsync_throws_for_protocol_errors_and_responses_without_results()
    {
        var socket = new FakeWebSocket();
        await using var browser = new CardBrowser(socket);

        var failedCommand = browser.SendAsync("Page.unsupported", new { }, null, CancellationToken.None);
        var failedRequest = await socket.ReadSentAsync();
        await socket.RespondErrorAsync(failedRequest.GetProperty("id").GetInt64(), -32_601, "Method not found");
        var protocolError = await Assert.ThrowsAsync<InvalidOperationException>(() => failedCommand);
        Assert.Contains("Page.unsupported", protocolError.Message, StringComparison.Ordinal);
        Assert.Contains("-32601", protocolError.Message, StringComparison.Ordinal);
        Assert.Contains("Method not found", protocolError.Message, StringComparison.Ordinal);

        var incompleteCommand = browser.SendAsync("Page.incomplete", new { }, null, CancellationToken.None);
        var incompleteRequest = await socket.ReadSentAsync();
        await socket.EmitAsync(new { id = incompleteRequest.GetProperty("id").GetInt64() });
        var incompleteError = await Assert.ThrowsAsync<InvalidOperationException>(() => incompleteCommand);
        Assert.Contains("neither a result nor an error", incompleteError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendAsync_finishes_a_started_frame_when_the_capture_stops_waiting()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var socket = new FakeWebSocket { WriteBarrier = release.Task };
        await using var browser = new CardBrowser(socket);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var first = browser.SendAsync("Page.navigate", new { }, null, stop.Token, deadline.Token);
        var navigation = await socket.ReadSentAsync();
        await stop.CancelAsync();
        Assert.False(socket.LastWriteToken.IsCancellationRequested);
        Assert.False(first.IsCompleted);

        var next = browser.SendAsync("Browser.getVersion", new { }, null, deadline.Token);
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var version = await socket.ReadSentAsync();
        await socket.RespondAsync(navigation.GetProperty("id").GetInt64(), new { stale = true });
        await socket.RespondAsync(version.GetProperty("id").GetInt64(), new { product = "Chrome" });
        Assert.Equal("Chrome", (await next).GetProperty("product").GetString());
    }

    [Fact]
    public async Task SendAsync_interrupts_a_blocked_frame_at_the_write_deadline()
    {
        var socket = new FakeWebSocket { WriteBarrier = Task.Delay(Timeout.InfiniteTimeSpan) };
        await using var browser = new CardBrowser(socket);
        using var deadline = new CancellationTokenSource();
        // Keep the reply wait live so only the blocked frame can report cancellation.
        var command = browser.SendAsync("Page.navigate", new { }, null, CancellationToken.None, deadline.Token);
        await socket.ReadSentAsync();
        Assert.False(command.IsCompleted);

        await deadline.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task SendAsync_cancellation_removes_pending_request_and_ignores_late_response()
    {
        var socket = new FakeWebSocket();
        await using var browser = new CardBrowser(socket);
        using var cancellation = new CancellationTokenSource();
        var canceledCommand = browser.SendAsync("Page.neverReplies", new { }, null, cancellation.Token);
        var canceledRequest = await socket.ReadSentAsync();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledCommand);

        await socket.RespondAsync(canceledRequest.GetProperty("id").GetInt64(), new { stale = true });
        await socket.EmitAsync(new { method = "Runtime.executionContextCreated", @params = new { id = 7 } });
        var eventAfterStaleResponse = await browser.Events.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Runtime.executionContextCreated", eventAfterStaleResponse.GetProperty("method").GetString());

        var nextCommand = browser.SendAsync("Page.next", new { }, null, CancellationToken.None);
        var nextRequest = await socket.ReadSentAsync();
        await socket.RespondAsync(nextRequest.GetProperty("id").GetInt64(), new { succeeded = true });
        var result = await nextCommand;
        Assert.True(result.GetProperty("succeeded").GetBoolean());
    }

    [Fact]
    public async Task SendAsync_propagates_socket_send_failure_and_remains_usable()
    {
        var socket = new FakeWebSocket { NextSendFailure = new IOException("simulated send failure") };
        await using var browser = new CardBrowser(socket);

        var sendFailure = await Assert.ThrowsAsync<IOException>(() =>
            browser.SendAsync("Page.first", new { }, null, CancellationToken.None));
        Assert.Contains("simulated send failure", sendFailure.Message, StringComparison.Ordinal);

        var nextCommand = browser.SendAsync("Page.second", new { }, null, CancellationToken.None);
        var nextRequest = await socket.ReadSentAsync();
        await socket.RespondAsync(nextRequest.GetProperty("id").GetInt64(), new { succeeded = true });
        Assert.True((await nextCommand).GetProperty("succeeded").GetBoolean());
    }

    [Fact]
    public async Task Unexpected_websocket_close_fails_pending_commands_and_completes_events()
    {
        var socket = new FakeWebSocket();
        await using var browser = new CardBrowser(socket);
        var pendingCommand = browser.SendAsync("Page.wait", new { }, null, CancellationToken.None);
        _ = await socket.ReadSentAsync();

        await socket.CloseFromPeerAsync();

        await Assert.ThrowsAsync<IOException>(() => pendingCommand);
        await Assert.ThrowsAsync<IOException>(async () => await browser.Events.Completion);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            browser.SendAsync("Page.afterClose", new { }, null, CancellationToken.None));
    }

    [Fact]
    public async Task DisposeAsync_is_idempotent_completes_events_and_removes_owned_profile()
    {
        using var directory = new TemporaryDirectory();
        var profile = TestPathUtils.PathUnder(directory.Path, "profile");
        var profileFile = TestPathUtils.PathUnder(profile, "state", "Preferences");
        Directory.CreateDirectory(Path.GetDirectoryName(profileFile)!);
        await File.WriteAllTextAsync(profileFile, "isolated profile");
        var socket = new FakeWebSocket();
        var browser = new CardBrowser(socket, process: null, profileDirectory: profile);

        await browser.DisposeAsync();
        await browser.DisposeAsync();

        Assert.False(Directory.Exists(profile));
        await browser.Events.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            browser.SendAsync("Page.afterDispose", new { }, null, CancellationToken.None));
    }

    [Fact]
    public async Task DisposeAsync_preserves_the_original_error_if_the_profile_cannot_be_removed()
    {
        using var directory = new TemporaryDirectory();
        var profile = TestPathUtils.PathUnder(directory.Path, "occupied");
        await File.WriteAllTextAsync(profile, "conflict");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var browser = new CardBrowser(new FakeWebSocket(), profileDirectory: profile);
            throw new InvalidOperationException("Capture failed");
        });

        Assert.Equal("Capture failed", exception.Message);
        Assert.Equal("conflict", await File.ReadAllTextAsync(profile));
    }

    [Fact]
    public async Task DisposeAsync_retains_the_profile_when_process_termination_cannot_be_confirmed()
    {
        using var directory = new TemporaryDirectory();
        var profile = TestPathUtils.PathUnder(directory.Path, "profile");
        Directory.CreateDirectory(profile);
        var logger = new RecordingLogger();
        // An unassociated process fails before termination without touching any running process.
        var browser = new CardBrowser(new FakeWebSocket(), new Process(), profile, logger);

        await browser.DisposeAsync();

        Assert.True(Directory.Exists(profile));
        Assert.Contains(logger.Warnings, warning => warning.Contains("PID", StringComparison.Ordinal)
            && warning.Contains(profile, StringComparison.Ordinal) && warning.Contains("Inspect", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LaunchAsync_rejects_caller_cancellation_before_creating_a_profile()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var profilesBefore = FindCardBrowserProfiles();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CardBrowser.LaunchAsync("unused-browser-path", cancellation.Token));

        Assert.Equal(profilesBefore, FindCardBrowserProfiles());
    }

    [Fact]
    public async Task LaunchAsync_cleans_profile_when_executable_cannot_start()
    {
        using var directory = new TemporaryDirectory();
        var missingExecutable = TestPathUtils.PathUnder(directory.Path, "missing-browser");
        var profilesBefore = FindCardBrowserProfiles();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CardBrowser.LaunchAsync(missingExecutable, CancellationToken.None));

        Assert.Contains("RWEXPORT-CARD-001", exception.Message, StringComparison.Ordinal);
        Assert.Equal(profilesBefore, FindCardBrowserProfiles());
    }

    [ChromeFact]
    public async Task LaunchAsync_starts_real_browser_and_serves_concurrent_cdp_requests()
    {
        var executable = CardBrowser.Discover(null);
        var profilesBefore = FindCardBrowserProfiles();
        await using (var browser = await CardBrowser.LaunchAsync(executable, CancellationToken.None))
        {
            var requests = Enumerable.Range(0, 3)
                .Select(_ => browser.SendAsync("Browser.getVersion", new { }, null, CancellationToken.None))
                .ToArray();
            var versions = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.All(versions, version =>
            {
                Assert.True(version.TryGetProperty("product", out var product));
                Assert.Contains("Chrome", product.GetString(), StringComparison.OrdinalIgnoreCase);
            });
        }

        Assert.Equal(profilesBefore, FindCardBrowserProfiles());
    }

    private static readonly string[] BrowserCommandNames =
    [
        "chrome.exe",
        "msedge.exe",
        "chromium.exe",
        "Google Chrome",
        "Chromium",
        "Microsoft Edge",
        "google-chrome",
        "google-chrome-stable",
        "chromium",
        "chromium-browser",
        "microsoft-edge",
        "microsoft-edge-stable"
    ];

    private static string CreateExecutable(string root, string name)
    {
        var path = TestPathUtils.PathUnder(root, name);
        File.WriteAllText(path, "test executable");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        return path;
    }

    private static bool IsSameOrUnder(string root, string candidate)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullCandidate = Path.GetFullPath(candidate);
        var prefix = fullRoot + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static string[] FindCardBrowserProfiles() =>
        Directory.GetDirectories(Path.GetTempPath(), CardBrowser.ProfileDirectoryPrefix + "*", SearchOption.TopDirectoryOnly)
            .OrderBy(static path => path, StringComparer.Ordinal)
            .ToArray();

    private sealed class TemporaryDirectory : IDisposable
    {
        internal TemporaryDirectory()
        {
            Path = TestPathUtils.PathUnder(System.IO.Path.GetTempPath(), "appsurface-card-browser-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        internal string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        internal List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private sealed class FakeWebSocket : WebSocket
    {
        private readonly System.Threading.Channels.Channel<SocketFrame> _incoming =
            System.Threading.Channels.Channel.CreateUnbounded<SocketFrame>();
        private readonly System.Threading.Channels.Channel<JsonElement> _sent =
            System.Threading.Channels.Channel.CreateUnbounded<JsonElement>();
        private WebSocketState _state = WebSocketState.Open;
        private WebSocketCloseStatus? _closeStatus;
        private string? _closeStatusDescription;
        private SocketFrame? _currentFrame;
        private int _frameOffset;

        public Exception? NextSendFailure { get; set; }

        /// <summary>Token used for the most recent frame, recorded before the test receives it.</summary>
        internal CancellationToken LastWriteToken { get; private set; }

        /// <summary>Delays completion of a frame after its contents become visible to the test.</summary>
        internal Task? WriteBarrier { get; init; }

        public override WebSocketCloseStatus? CloseStatus => _closeStatus;

        public override string? CloseStatusDescription => _closeStatusDescription;

        public override WebSocketState State => _state;

        public override string? SubProtocol => null;

        internal async Task<JsonElement> ReadSentAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await _sent.Reader.ReadAsync(timeout.Token);
        }

        internal async Task RespondAsync(long requestId, object result)
        {
            await EnqueueTextAsync(JsonSerializer.Serialize(new { id = requestId, result }));
        }

        internal async Task RespondErrorAsync(long requestId, int code, string message)
        {
            await EnqueueTextAsync(JsonSerializer.Serialize(new { id = requestId, error = new { code, message } }));
        }

        internal Task EmitAsync(object message) => EnqueueTextAsync(JsonSerializer.Serialize(message));

        internal async Task CloseFromPeerAsync()
        {
            _state = WebSocketState.CloseReceived;
            await _incoming.Writer.WriteAsync(new SocketFrame(null, WebSocketMessageType.Close, null));
        }

        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            _incoming.Writer.TryWrite(new SocketFrame(null, WebSocketMessageType.Close, null));
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override async Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _closeStatus = closeStatus;
            _closeStatusDescription = statusDescription;
            _state = WebSocketState.CloseSent;
            await _incoming.Writer.WriteAsync(new SocketFrame(null, WebSocketMessageType.Close, null), cancellationToken);
        }

        public override void Dispose()
        {
            _state = WebSocketState.Closed;
            _incoming.Writer.TryComplete();
            _sent.Writer.TryComplete();
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer,
            CancellationToken cancellationToken)
        {
            var frame = _currentFrame ?? await _incoming.Reader.ReadAsync(cancellationToken);
            if (frame.Failure is not null)
            {
                throw frame.Failure;
            }

            if (frame.MessageType == WebSocketMessageType.Close)
            {
                _state = WebSocketState.CloseReceived;
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, frame.CloseStatus, null);
            }

            var payload = frame.Payload ?? [];
            var count = Math.Min(buffer.Count, payload.Length - _frameOffset);
            payload.AsMemory(_frameOffset, count).CopyTo(buffer.AsMemory());
            _frameOffset += count;
            var finished = _frameOffset == payload.Length;
            _currentFrame = finished ? null : frame;
            if (finished)
            {
                _frameOffset = 0;
            }

            return new WebSocketReceiveResult(count, frame.MessageType, finished);
        }

        public override async Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (NextSendFailure is { } failure)
            {
                NextSendFailure = null;
                throw failure;
            }

            if (_state != WebSocketState.Open)
            {
                throw new WebSocketException("The fake websocket is not open.");
            }

            if (messageType != WebSocketMessageType.Text || !endOfMessage)
            {
                throw new InvalidOperationException("The CDP client sent an unexpected websocket frame.");
            }

            using var document = JsonDocument.Parse(buffer.AsMemory());
            LastWriteToken = cancellationToken;
            await _sent.Writer.WriteAsync(document.RootElement.Clone(), cancellationToken);
            if (WriteBarrier is not null)
            {
                await WriteBarrier.WaitAsync(cancellationToken);
            }
        }

        private Task EnqueueTextAsync(string value) =>
            _incoming.Writer.WriteAsync(new SocketFrame(Encoding.UTF8.GetBytes(value), WebSocketMessageType.Text, null)).AsTask();

        private sealed record SocketFrame(byte[]? Payload, WebSocketMessageType MessageType, Exception? Failure, WebSocketCloseStatus? CloseStatus = null);
    }
}
