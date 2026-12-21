using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using ForgeTrust.AppSurface.Core;
using Microsoft.Extensions.Logging;

namespace ForgeTrust.AppSurface.Cli;

/// <summary>Owns one temporary Chrome profile, process and browser-level DevTools connection per export.</summary>
internal sealed partial class CardBrowser : IAsyncDisposable
{
    internal const string DiagnosticCode = "RWEXPORT-CARD-001";
    /// <summary>Scopes cleanup diagnostics to this exporter when multiple builds share a temporary directory.</summary>
    internal static string ProfileDirectoryPrefix => $"appsurface-card-browser-{Environment.ProcessId}-";
    private readonly WebSocket _socket;
    private readonly ILogger? _logger;
    private readonly Process? _process;
    private readonly string? _profile;
    private readonly SemaphoreSlim _sendLock = new(1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private const int MaxPendingEvents = 4096;
    private const int MaxPendingEventBytes = 16 * 1024 * 1024;
    // A blocked HTTP resource must not allow the browser to grow an unlimited event backlog.
    private readonly Channel<PendingEvent> _events = Channel.CreateBounded<PendingEvent>(MaxPendingEvents);
    private readonly Task _reader;
    private readonly CancellationTokenSource _closed = new();
    private long _nextId;
    private long _pendingEventBytes;
    private int _disposed;
    private volatile bool _disconnected;

    /// <summary>Starts reading the connected socket. Ownership of the optional process and profile transfers here.</summary>
    internal CardBrowser(WebSocket webSocket, Process? process = null, string? profileDirectory = null, ILogger? logger = null)
    {
        _socket = webSocket ?? throw new ArgumentNullException(nameof(webSocket));
        _process = process;
        _profile = profileDirectory;
        _logger = logger;
        Events = new EventReader(this, _events.Reader);
        _reader = ReceiveAsync();
    }

    /// <summary>Unsolicited CDP messages, including their session IDs, in receive order.</summary>
    public ChannelReader<JsonElement> Events { get; }

    /// <summary>Explicit paths take precedence over installed browsers. Invalid overrides fail closed.</summary>
    public static string Discover(string? browserPath)
        => Discover(browserPath, Environment.GetEnvironmentVariable("APPSURFACE_BROWSER"),
            Candidates(OperatingSystem.IsMacOS() ? OSPlatform.OSX : OperatingSystem.IsWindows() ? OSPlatform.Windows : OSPlatform.Linux,
                Environment.GetEnvironmentVariable("PATH") ?? ""));

    /// <summary>Resolves the configured executable or the first executable found on the platform.</summary>
    internal static string Discover(string? browserPath, string? environment, IEnumerable<string> candidates)
    {
        var configured = browserPath ?? (string.IsNullOrWhiteSpace(environment) ? null : environment);
        foreach (var candidate in configured is null ? candidates : [configured])
        {
            if (File.Exists(candidate) && (OperatingSystem.IsWindows() || Access(candidate, ExecutePermission) == 0))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new InvalidOperationException(
             $"{DiagnosticCode}: Install Chrome, Chromium or Edge, or specify a valid executable with --browser-path or APPSURFACE_BROWSER.");
    }

    private const int ExecutePermission = 1; // POSIX X_OK

    /// <summary>Checks the calling user's execute permission, including directory and group access.</summary>
    [LibraryImport("libc", EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Access(string path, int mode);

    /// <summary>Checks standard install directories before absolute PATH entries. Never searches the current directory implicitly.</summary>
    internal static IEnumerable<string> Candidates(OSPlatform platform, string path)
    {
        string[] names = ["google-chrome", "google-chrome-stable", "chromium", "chromium-browser", "microsoft-edge", "microsoft-edge-stable"];
        if (platform == OSPlatform.OSX)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var root in new[] { "/Applications", PathUtils.PathUnder(home, "Applications") })
            {
                foreach (var app in new[] { "Google Chrome", "Chromium", "Microsoft Edge" })
                {
                    yield return PathUtils.PathUnder(root, app + ".app", "Contents", "MacOS", app);
                }
            }
        }
        else if (platform == OSPlatform.Windows)
        {
            names = ["chrome.exe", "chromium.exe", "msedge.exe"];
            var folders = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData };
            foreach (var root in folders.Select(Environment.GetFolderPath).Where(root => root.Length != 0))
            {
                yield return PathUtils.PathUnder(root, "Google", "Chrome", "Application", "chrome.exe");
                yield return PathUtils.PathUnder(root, "Microsoft", "Edge", "Application", "msedge.exe");
                yield return PathUtils.PathUnder(root, "Chromium", "Application", "chrome.exe");
            }
        }
        else
        {
            path = string.Join(Path.PathSeparator, "/usr/bin", "/usr/local/bin", "/snap/bin", path);
        }

        foreach (var root in path.Split(Path.PathSeparator).Where(Path.IsPathFullyQualified))
        {
            foreach (var name in names)
            {
                yield return PathUtils.PathUnder(root, name);
            }
        }
    }

    /// <summary>Starts Chrome with a fresh profile. Only a loopback endpoint from that profile is accepted.</summary>
    public static async Task<CardBrowser> LaunchAsync(string executable, CancellationToken cancellationToken, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        cancellationToken.ThrowIfCancellationRequested();
        var profile = Directory.CreateTempSubdirectory(ProfileDirectoryPrefix).FullName;
        var socket = new ClientWebSocket();
        Process? process = null;
        CardBrowser? browser = null;
        try
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList =
                {
                    "--headless=new", "--hide-scrollbars", "--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0",
                    "--user-data-dir=" + profile, "--no-first-run", "--no-default-browser-check",
                    "--disable-background-networking", "--disable-component-update", "--disable-default-apps",
                    "--disable-extensions", "--disable-sync", "--dns-prefetch-disable", "--host-resolver-rules=MAP * ~NOTFOUND",
                    "--disable-features=PreconnectToSearch,PreconnectOnRedirect,Prerender2", "about:blank"
                }
            };
            process = Process.Start(start)!;
            // Drain Chrome's diagnostics without printing its temporary DevTools endpoint.
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var portFile = PathUtils.PathUnder(profile, "DevToolsActivePort");
            while (!process.HasExited)
            {
                await Task.Delay(40, timeout.Token);
                if (File.Exists(portFile) && Endpoint(await File.ReadAllLinesAsync(portFile, timeout.Token)) is { } endpoint)
                {
                    socket.Options.Proxy = null;
                    await socket.ConnectAsync(endpoint, timeout.Token);
                    browser = new CardBrowser(socket, process, profile, logger);
                    return browser;
                }
            }

            throw new InvalidOperationException($"Browser exited with code {process.ExitCode}.");
        }
        catch (Exception ex) when (ExceptionFilters.IsNonFatal(ex)
            && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"{DiagnosticCode}: Could not start the configured browser. Check --browser-path and APPSURFACE_BROWSER. " +
                $"For a confined browser, set TMPDIR to a location shared with Chrome. {ex.Message}", ex);
        }
        finally
        {
            // Startup owns the socket, child and profile until the browser takes them over.
            if (browser is null)
            {
                socket.Dispose();
                await CleanupAsync(process, profile, logger);
            }
        }
    }

    /// <summary>Accepts only a complete Chrome port file with a browser target ID.</summary>
    internal static Uri? Endpoint(string[] lines)
    {
        const string prefix = "/devtools/browser/";
        return lines.Length >= 2 && ushort.TryParse(lines[0], out var port) && port > 0
            && lines[1].StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(lines[1][prefix.Length..], "D", out _)
            ? new Uri($"ws://127.0.0.1:{port}{lines[1]}")
            : null;
    }

    /// <summary>Serializes sends but allows responses to arrive out of order, including during a paused navigation.</summary>
    /// <remarks>
    /// By default, cancellation applies to the entire command. If a peer operation can stop the
    /// reply wait early, supply the render deadline for the frame write. Interrupting a write
    /// can abort the shared WebSocket. Queued commands and replies still honor the early stop.
    /// </remarks>
    public async Task<JsonElement> SendAsync(string method, object parameters, string? sessionId,
        CancellationToken cancellationToken, CancellationToken? writeDeadline = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var id = Interlocked.Increment(ref _nextId);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Request(id, method, parameters, sessionId));
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        try
        {
            await _sendLock.WaitAsync(cancellationToken);
            try
            {
                if (_disconnected)
                {
                    throw new InvalidOperationException("Browser connection closed.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                await _socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, writeDeadline ?? cancellationToken);
            }
            finally
            {
                _sendLock.Release();
            }

            var message = await reply.Task.WaitAsync(cancellationToken);
            if (message.TryGetProperty("error", out var error))
            {
                throw new InvalidOperationException($"{method} failed: {error}");
            }

            return message.TryGetProperty("result", out var result)
                ? result
                : throw new InvalidOperationException($"{method} returned neither a result nor an error.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Demultiplexes CDP replies and events. Closing the connection releases all pending callers.</summary>
    private async Task ReceiveAsync()
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult frame;
                do
                {
                    frame = await _socket.ReceiveAsync(buffer.AsMemory(), _closed.Token);
                    if (frame.MessageType != WebSocketMessageType.Text)
                    {
                        throw new IOException("Browser connection closed or received a non-text message.");
                    }

                    // A 16-megapixel RGBA screenshot fits even with base64 framing.
                    if (message.Length + frame.Count > 96 * 1024 * 1024)
                    {
                        throw new InvalidOperationException("Browser response exceeded 96 MiB.");
                    }

                    message.Write(buffer, 0, frame.Count);
                }
                while (!frame.EndOfMessage);

                var json = JsonSerializer.Deserialize<JsonElement>(message.GetBuffer().AsSpan(0, (int)message.Length));
                if (json.TryGetProperty("id", out var id))
                {
                    _pending.GetValueOrDefault(id.GetInt64())?.TrySetResult(json);
                }
                else if (!TryQueueEvent(json, checked((int)message.Length)))
                {
                    // Blocking here would also stop replies to Fetch.fulfillRequest.
                    throw new InvalidOperationException("The browser exceeded the pending social card event limit (4096 events or 16 MiB).");
                }
            }
        }
        catch (Exception ex)
        {
            // Publish the terminal state before taking the final snapshot of pending callers.
            _disconnected = true;
            _events.Writer.TryComplete(_closed.IsCancellationRequested ? null : ex);
            foreach (var reply in _pending.Values)
            {
                reply.TrySetException(ex);
            }
        }
    }

    /// <summary>Reserves wire bytes before publishing an event so a concurrent reader can release them.</summary>
    private bool TryQueueEvent(JsonElement json, int byteLength)
    {
        var pendingBytes = Interlocked.Add(ref _pendingEventBytes, byteLength);
        if (pendingBytes <= MaxPendingEventBytes && _events.Writer.TryWrite(new PendingEvent(json, byteLength)))
        {
            return true;
        }

        Interlocked.Add(ref _pendingEventBytes, -byteLength);
        return false;
    }

    private readonly record struct PendingEvent(JsonElement Json, int ByteLength);

    /// <summary>Releases the byte reservation on every read while preserving channel reader semantics.</summary>
    private sealed class EventReader(CardBrowser owner, ChannelReader<PendingEvent> reader) : ChannelReader<JsonElement>
    {
        public override Task Completion => reader.Completion;
        public override bool CanCount => reader.CanCount;
        public override int Count => reader.Count;
        public override bool CanPeek => reader.CanPeek;

        public override bool TryPeek(out JsonElement item)
        {
            var found = reader.TryPeek(out var entry);
            item = entry.Json;
            return found;
        }

        public override bool TryRead(out JsonElement item)
        {
            if (reader.TryRead(out var entry))
            {
                Interlocked.Add(ref owner._pendingEventBytes, -entry.ByteLength);
                item = entry.Json;
                return true;
            }

            item = default;
            return false;
        }

        public override async ValueTask<JsonElement> ReadAsync(CancellationToken cancellationToken = default)
        {
            var entry = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref owner._pendingEventBytes, -entry.ByteLength);
            return entry.Json;
        }

        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
            reader.WaitToReadAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _closed.CancelAsync();
        _socket.Abort();
        _socket.Dispose();
        await _reader;
        _closed.Dispose();
        await CleanupAsync(_process, _profile, _logger);
    }

    /// <summary>Terminates only the child tree we launched and removes its private profile after exit.</summary>
    private static async Task CleanupAsync(Process? process, string? profile, ILogger? logger)
    {
        int? processId = null;
        var exited = process is null;
        using (process)
        {
            try
            {
                if (process is not null)
                {
                    processId = process.Id;
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }

                    exited = true;
                }
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception
                or NotSupportedException or AggregateException)
            {
                logger?.LogWarning(ex, "Unable to confirm termination of the social card browser process tree for PID {ProcessId}. " +
                    "Retaining profile {Profile}. Inspect and stop the process tree before removing the profile.", processId, profile);
            }
        }

        if (!exited)
        {
            return;
        }

        if (profile != null)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(profile, recursive: true);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 4)
                    {
                        logger?.LogWarning(ex, "Could not remove the temporary social card profile {Profile}.", profile);
                        return;
                    }

                    await Task.Delay(100);
                }
            }
        }
    }

    private sealed record Request(long id, string method, object @params,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? sessionId);
}
