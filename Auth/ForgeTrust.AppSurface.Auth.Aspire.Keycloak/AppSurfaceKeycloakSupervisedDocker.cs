using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Runs bounded, read-only Docker inventory commands against an explicitly approved local socket.</summary>
/// <remarks>Failures are deliberately generic and never include command arguments, daemon output, or inspected JSON.</remarks>
internal sealed class SupervisedDocker
{
    private const int MaximumOutputBytes = 1024 * 1024;
    private const int MaximumArgumentCount = 128;
    private const int MaximumArgumentBytes = 64 * 1024;
    private static readonly TimeSpan CommandDeadline = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CleanupDeadline = TimeSpan.FromSeconds(1);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly string _endpoint;
    private readonly string _clientExecutable = "docker";
    private readonly Func<CancellationToken, string[], Task<string>>? _inventoryCommand;

    /// <summary>Uses the approved local socket and can accept deterministic command responses for inventory tests.</summary>
    /// <param name="endpoint">The exact approved Docker Unix endpoint.</param>
    /// <param name="inventoryCommand">Test transport. Production calls use the bounded Docker client process.</param>
    internal SupervisedDocker(string endpoint, Func<CancellationToken, string[], Task<string>>? inventoryCommand = null)
    {
        _endpoint = endpoint;
        _inventoryCommand = inventoryCommand;
    }

    /// <summary>Runs the production command supervision path with a synthetic client executable.</summary>
    /// <param name="endpoint">The exact approved Docker Unix endpoint.</param>
    /// <param name="clientExecutable">Absolute executable path owned by the test.</param>
    internal SupervisedDocker(string endpoint, string clientExecutable) : this(endpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientExecutable);
        if (!Path.IsPathFullyQualified(clientExecutable))
            throw new ArgumentException("The synthetic Docker client path must be absolute.", nameof(clientExecutable));
        _clientExecutable = clientExecutable;
    }

    /// <summary>Checks the endpoint and exact Docker command arguments without dispatching the command.</summary>
    /// <exception cref="IOException">The endpoint or arguments fail local admission.</exception>
    internal void ValidateCommandArguments(string[]? args)
    {
        if (!IsSupportedEndpoint(_endpoint) || args is null || args.Length > MaximumArgumentCount
            || args.Any(argument => argument is null || argument.IndexOf('\0') >= 0)
            || ArgumentBytes(args) > MaximumArgumentBytes)
            throw Failure();
    }

    /// <summary>Runs one Docker CLI argument vector without a shell and returns bounded, trimmed standard output.</summary>
    /// <param name="ct">Cancellation token for the command; cancellation kills the local Docker client.</param>
    /// <param name="args">Docker subcommand and arguments, passed individually through <see cref="ProcessStartInfo.ArgumentList"/>.</param>
    /// <returns>Standard output, limited to one mebibyte before UTF-8 decoding.</returns>
    /// <remarks>Standard error is discarded and has the same independent byte limit as standard output. After caller cancellation the client is killed without waiting to confirm its exit. Internal deadline cleanup is bounded to one second and is interrupted immediately if the caller cancels.</remarks>
    /// <exception cref="OperationCanceledException">The caller cancelled the command.</exception>
    /// <exception cref="IOException">The endpoint, process, output, exit status, or command deadline could not be verified.</exception>
    internal async Task<string> RunAsync(CancellationToken ct, params string[] args)
    {
        ct.ThrowIfCancellationRequested();
        ValidateCommandArguments(args);

        if (_inventoryCommand is not null)
        {
            try
            {
                var output = await _inventoryCommand(ct, args).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (StrictUtf8.GetByteCount(output) > MaximumOutputBytes)
                    throw Failure();
                return output.Trim();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { throw Failure(); }
        }

        var start = new ProcessStartInfo(_clientExecutable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--host");
        start.ArgumentList.Add(_endpoint);
        foreach (var argument in args)
            start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        using var deadline = new CancellationTokenSource(CommandDeadline);
        using var command = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        Task<byte[]>? stdout = null;
        Task? stderr = null;
        try
        {
            if (!process.Start())
                throw Failure();

            stdout = ReadStdoutAsync(process.StandardOutput.BaseStream, command);
            stderr = DrainPipeAsync(process.StandardError.BaseStream, Stream.Null, command);
            await process.WaitForExitAsync(command.Token).ConfigureAwait(false);
            var bytes = await stdout.ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw Failure();

            return StrictUtf8.GetString(bytes).Trim();
        }
        catch (Exception)
        {
            if (ct.IsCancellationRequested)
            {
                KillWithoutWaiting(process, command, stdout, stderr);
                throw new OperationCanceledException(ct);
            }
            await StopAndReapAsync(process, command, stdout, stderr, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);
            throw Failure();
        }
    }

    /// <summary>Reads the selected local daemon's identifier using Docker's informational command.</summary>
    /// <param name="ct">Cancellation token for the bounded command.</param>
    /// <returns>The nonempty daemon identifier reported by the selected local socket.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled the command.</exception>
    /// <exception cref="IOException">The daemon identifier could not be verified.</exception>
    internal async Task<string> DaemonAsync(CancellationToken ct)
    {
        try
        {
            var id = await RunAsync(ct, "info", "--format", "{{.ID}}").ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl))
                throw Failure();
            return id;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { throw Failure(); }
    }

    /// <summary>Reads the local image identifier used in a durable container launch intent.</summary>
    /// <param name="image">The configured image reference.</param>
    /// <param name="ct">Cancellation token for the bounded Docker command.</param>
    /// <returns>The nonblank image identifier from exactly one inspect object.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled the command.</exception>
    /// <exception cref="IOException">The image identifier could not be verified.</exception>
    internal async Task<string> ImageIdAsync(string image, CancellationToken ct)
    {
        try
        {
            return await ReadInspectAsync(ct, static item =>
            {
                var id = RequiredString(item, "Id");
                if (string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl))
                    throw Failure();
                return id;
            }, "image", "inspect", image).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { throw Failure(); }
    }

    /// <summary>Returns a local Docker volume only after an exact list snapshot and matching inspect.</summary>
    /// <param name="name">The exact Docker volume name to inventory.</param>
    /// <param name="ct">Cancellation token for each bounded Docker command.</param>
    /// <returns><see langword="null"/> only when the exact name is absent from a successful list snapshot.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled an inventory command.</exception>
    /// <exception cref="IOException">The list, inspection, identity, local-volume profile, or mountpoint could not be verified.</exception>
    internal async Task<SupervisedVolume?> VolumeAsync(string name, CancellationToken ct)
    {
        try
        {
            if (!IsSupportedVolumeName(name))
                throw Failure();

            var snapshot = await RunAsync(ct, "volume", "ls", "--format", "{{.Name}}").ConfigureAwait(false);
            if (!snapshot.Split('\n', StringSplitOptions.RemoveEmptyEntries).Contains(name, StringComparer.Ordinal))
                return null;

            return await ReadInspectAsync(ct, item => ReadObservedVolume(item, name), "volume", "inspect", name)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { throw Failure(); }
    }

    /// <summary>Lists full native identifiers for all containers attached to the exact named volume.</summary>
    /// <param name="volumeName">The exact Docker volume name whose attachments are observed.</param>
    /// <param name="ct">Cancellation token for the bounded Docker command.</param>
    /// <returns>Distinct full native container identifiers, or an empty array for a successful empty snapshot.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled the command.</exception>
    /// <exception cref="IOException">The attachment snapshot or any returned identifier could not be verified.</exception>
    internal async Task<string[]> AttachmentsAsync(string volumeName, CancellationToken ct)
    {
        try
        {
            if (!IsSupportedVolumeName(volumeName))
                throw Failure();

            return await ListContainerIdsAsync("volume=" + volumeName, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { throw Failure(); }
    }

    /// <summary>Observes liveness and completion by exact name, full identifier when known, and run label.</summary>
    /// <param name="name">The exact Docker container name, without Docker inspect's leading slash.</param>
    /// <param name="expectedId">The required full native identifier, or <see langword="null"/> when only the name is known.</param>
    /// <param name="expectedRun">The exact value required for the <c>appsurface.run</c> configuration label.</param>
    /// <param name="ct">Cancellation token for each bounded Docker command.</param>
    /// <returns>A detached observation, or <see langword="null"/> only when the required name and identifier are both absent.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled an inventory command.</exception>
    /// <exception cref="IOException">The name, identifier, inspect snapshot, run label, or required field shape could not be verified.</exception>
    internal Task<SupervisedContainerState?> ContainerStateAsync(
        string name, string? expectedId, string expectedRun, CancellationToken ct) =>
        InspectContainerAsync(name, expectedId, expectedRun, ct, static (_, _, state, _) => state);

    /// <summary>Observes container state and its required execution profile from one exact inspect snapshot.</summary>
    /// <param name="name">The exact Docker container name, without Docker inspect's leading slash.</param>
    /// <param name="expectedId">The full recorded identifier, or <see langword="null"/> when only the name is known.</param>
    /// <param name="expectedRun">The exact value required for the <c>appsurface.run</c> configuration label.</param>
    /// <param name="ct">Cancellation token for each bounded Docker command.</param>
    /// <returns>A detached inventory, or <see langword="null"/> only when the required name and identifier are both absent.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled an inventory command.</exception>
    /// <exception cref="IOException">The identity, state, or required profile fields could not be verified.</exception>
    internal Task<SupervisedContainerInventory?> ContainerInventoryAsync(
        string name, string? expectedId, string expectedRun, CancellationToken ct) =>
        InspectContainerAsync(name, expectedId, expectedRun, ct,
            static (item, host, state, execution) => new SupervisedContainerInventory(state, ReadProfile(item, host, execution)));

    private async Task<T?> InspectContainerAsync<T>(string name, string? expectedId, string expectedRun,
        CancellationToken ct, Func<JsonElement, JsonElement, SupervisedContainerState, SupervisedContainerExecutionSettings, T> project)
        where T : class
    {
        try
        {
            if (!IsDockerName(name) || string.IsNullOrEmpty(expectedRun) || expectedRun.Any(char.IsControl)
                || expectedId is not null && !IsNativeId(expectedId))
                throw Failure();

            var byName = await ListContainerIdsAsync("name=^/" + name + "$", ct).ConfigureAwait(false);
            if (byName.Length > 1)
                throw Failure();

            if (byName.Length == 0)
            {
                if (expectedId is null)
                    return null;

                var byId = await ListContainerIdsAsync("id=" + expectedId, ct).ConfigureAwait(false);
                if (byId.Length == 0)
                    return null;

                // An ID still present without its exact recorded name is conflicting evidence.
                throw Failure();
            }
            if (expectedId is not null && byName[0] != expectedId)
                throw Failure();

            var id = expectedId ?? byName[0];
            return await ReadInspectAsync(ct, item =>
            {
                var host = RequiredObject(item, "HostConfig");
                var configuration = RequiredObject(item, "Config");
                var state = ReadContainerState(item, configuration, name, id, expectedRun);
                // State-only observations still qualify the required execution-setting fields.
                var execution = ReadExecutionSettings(item, configuration, host);
                return project(item, host, state, execution);
            }, "inspect", id).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { throw Failure(); }
    }

    private static async Task<byte[]> ReadStdoutAsync(Stream stream, CancellationTokenSource command)
    {
        using var output = new MemoryStream();
        await DrainPipeAsync(stream, output, command).ConfigureAwait(false);
        return output.ToArray();
    }

    /// <summary>Drains one pipe into its destination and cancels the command on per-pipe overflow.</summary>
    private static async Task DrainPipeAsync(Stream stream, Stream destination, CancellationTokenSource command)
    {
        var buffer = new byte[8192];
        var total = 0;
        while (true)
        {
            var count = await stream.ReadAsync(buffer, command.Token).ConfigureAwait(false);
            if (count == 0)
                return;
            total += count;
            if (total > MaximumOutputBytes)
            {
                command.Cancel();
                throw Failure();
            }
            destination.Write(buffer, 0, count);
        }
    }

    private static void KillWithoutWaiting(Process process, CancellationTokenSource command, Task? stdout, Task? stderr)
    {
        try { command.Cancel(); } catch { }
        KillClient(process);
        ObserveFailure(stdout);
        ObserveFailure(stderr);
    }

    private static async Task StopAndReapAsync(Process process, CancellationTokenSource command, Task? stdout, Task? stderr,
        CancellationToken callerToken)
    {
        try { command.Cancel(); } catch { }
        KillClient(process);

        using var deadline = new CancellationTokenSource(CleanupDeadline);
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline.Token);
        if (!callerToken.IsCancellationRequested)
        {
            try { await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false); } catch { }
            if (!callerToken.IsCancellationRequested && stdout is not null && stderr is not null)
            {
                try { await Task.WhenAll(stdout, stderr).WaitAsync(cleanup.Token).ConfigureAwait(false); } catch { }
            }
        }
        ObserveFailure(stdout);
        ObserveFailure(stderr);
    }

    private static void KillClient(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch { }
    }

    private static void ObserveFailure(Task? task)
    {
        if (task is not null)
            _ = task.ContinueWith(static completed => _ = completed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Builds the per-user Unix endpoint used by the default option and the exact command allowlist.</summary>
    /// <returns>The normalized endpoint, or an empty value if the user profile is unavailable.</returns>
    internal static string GetUserSocketEndpoint()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(profile)
            ? string.Empty
            : "unix://" + PathUtils.PathUnder(profile, ".docker", "run", "docker.sock").Replace('\\', '/');
    }

    private static bool IsSupportedEndpoint(string value)
    {
        try
        {
            if (string.IsNullOrEmpty(value))
                return false;

            return string.Equals(value, "unix:///var/run/docker.sock", StringComparison.Ordinal)
                || string.Equals(value, GetUserSocketEndpoint(), StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static long ArgumentBytes(string[] args)
    {
        try { return args.Sum(argument => (long)StrictUtf8.GetByteCount(argument)); }
        catch { return long.MaxValue; }
    }

    /// <summary>Checks the bounded volume name accepted by registration, leases, and volume inventory.</summary>
    internal static bool IsSupportedVolumeName(string? value) => value is { Length: >= 2 and <= 128 } && IsDockerName(value);

    private static bool IsDockerName(string? value) => !string.IsNullOrEmpty(value)
        && char.IsAsciiLetterOrDigit(value[0])
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-');

    private static bool IsNativeId(string? value) => value is { Length: 64 }
        && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsValidMountpoint(string value) => Path.IsPathFullyQualified(value)
        && value.StartsWith("/", StringComparison.Ordinal)
        && !value.Contains('\n') && !value.Contains('\r') && !value.Contains('\0') && !value.Contains(',');

    /// <summary>Lists and validates distinct full container identifiers for a single Docker filter.</summary>
    private async Task<string[]> ListContainerIdsAsync(string filter, CancellationToken ct)
    {
        var output = await RunAsync(ct, "ps", "-aq", "--no-trunc", "--filter", filter).ConfigureAwait(false);
        if (string.IsNullOrEmpty(output))
            return [];

        var ids = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (ids.Any(id => !IsNativeId(id)) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw Failure();
        return ids;
    }

    /// <summary>Reads one Docker inspect object and projects it while the JSON document is open.</summary>
    /// <remarks>The projection must return a detached result because the document is disposed before this method returns.</remarks>
    private async Task<T> ReadInspectAsync<T>(CancellationToken ct, Func<JsonElement, T> project, params string[] args)
    {
        var json = await RunAsync(ct, args).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 1 || root[0].ValueKind != JsonValueKind.Object)
            throw Failure();
        return project(root[0]);
    }

    private static SupervisedVolume ReadObservedVolume(JsonElement volume, string expectedName)
    {
        var name = RequiredString(volume, "Name");
        var driver = RequiredString(volume, "Driver");
        var scope = RequiredString(volume, "Scope");
        var createdAt = RequiredString(volume, "CreatedAt");
        var mountpoint = RequiredString(volume, "Mountpoint");
        var options = RequiredProperty(volume, "Options");
        var labels = RequiredProperty(volume, "Labels");

        if (!string.Equals(name, expectedName, StringComparison.Ordinal)
            || !string.Equals(driver, "local", StringComparison.Ordinal)
            || !string.Equals(scope, "local", StringComparison.Ordinal)
            || string.IsNullOrEmpty(createdAt)
            || !IsValidMountpoint(mountpoint)
            || options.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object)
            || options.ValueKind == JsonValueKind.Object && options.EnumerateObject().Any()
            || labels.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object))
            throw Failure();

        return new SupervisedVolume(name, driver, scope, createdAt, mountpoint);
    }

    private static SupervisedContainerState ReadContainerState(JsonElement item, JsonElement configuration,
        string expectedName, string expectedId, string expectedRun)
    {
        var id = RequiredString(item, "Id");
        if (id != expectedId)
            throw Failure();

        var nativeName = RequiredString(item, "Name");
        var labels = RequiredObject(configuration, "Labels");
        var run = RequiredString(labels, "appsurface.run");
        var state = RequiredObject(item, "State");
        var running = RequiredBoolean(state, "Running");
        var paused = RequiredBoolean(state, "Paused");
        var restarting = RequiredBoolean(state, "Restarting");
        var hostPid = RequiredInt32(state, "Pid");
        var status = RequiredString(state, "Status");

        if (nativeName != "/" + expectedName || run != expectedRun || string.IsNullOrEmpty(status))
            throw Failure();

        return new SupervisedContainerState(id, expectedName, running, paused, restarting, hostPid, status,
            OptionalInt32(state, "ExitCode"));
    }

    private static SupervisedContainerExecutionSettings ReadExecutionSettings(
        JsonElement item, JsonElement configuration, JsonElement host)
    {
        var image = RequiredString(configuration, "Image");
        var imageId = RequiredString(item, "Image");
        if (string.IsNullOrEmpty(image) || string.IsNullOrEmpty(imageId))
            throw Failure();

        var pidMode = RequiredString(host, "PidMode");
        var networkMode = RequiredString(host, "NetworkMode");
        var init = TryGetOptionalProperty(host, "Init", out var initElement)
            ? initElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False or JsonValueKind.Null => false,
                _ => throw Failure()
            }
            : false;
        var restartPolicy = RequiredString(RequiredObject(host, "RestartPolicy"), "Name");
        var privileged = RequiredBoolean(host, "Privileged");
        var readonlyRoot = RequiredBoolean(host, "ReadonlyRootfs");
        var user = RequiredString(configuration, "User");
        return new SupervisedContainerExecutionSettings(image, imageId, pidMode, networkMode, init,
            restartPolicy, privileged, readonlyRoot, user);
    }

    private static SupervisedContainerProfileProof ReadProfile(JsonElement item, JsonElement host,
        SupervisedContainerExecutionSettings execution)
    {
        var added = RequiredProperty(host, "CapAdd");
        var capAdd = added.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.Array => added.EnumerateArray().Select(value => OptionalElementString(value) ?? throw Failure()).ToArray(),
            _ => throw Failure()
        };
        var capDrop = RequiredStringArray(host, "CapDrop");
        var securityOptions = RequiredStringArray(host, "SecurityOpt");
        var mounts = RequiredProperty(item, "Mounts").EnumerateArray().Select(mount => new SupervisedObservedMount(
            OptionalElementString(mount, "Type"), OptionalElementString(mount, "Source"),
            OptionalElementString(mount, "Name"), OptionalElementString(mount, "Destination"),
            OptionalElementBoolean(mount, "RW"))).ToArray();
        var ports = RequiredProperty(host, "PortBindings");
        SupervisedObservedPortBinding[] portBindings = ports.ValueKind switch
        {
            JsonValueKind.Null => [],
            JsonValueKind.Object => ports.EnumerateObject().Select(property => new SupervisedObservedPortBinding(property.Name,
                property.Value.ValueKind == JsonValueKind.Array
                    ? property.Value.EnumerateArray().Select(mapping => new SupervisedObservedPortMapping(
                        OptionalElementString(mapping, "HostIp"), OptionalElementString(mapping, "HostPort"))).ToArray()
                    : null)).ToArray(),
            _ => throw Failure()
        };

        return new SupervisedContainerProfileProof(execution, capAdd, capDrop, securityOptions,
            RequiredProperty(host, "PidsLimit").GetInt64(), RequiredProperty(host, "Memory").GetInt64(),
            RequiredProperty(host, "Devices").GetArrayLength(), mounts, portBindings);
    }

    private static string?[] RequiredStringArray(JsonElement parent, string name) =>
        RequiredProperty(parent, name).EnumerateArray().Select(OptionalElementString).ToArray();

    private static string? OptionalElementString(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && TryGetOptionalProperty(parent, name, out var value)
            ? OptionalElementString(value)
            : null;

    private static string? OptionalElementString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? OptionalElementBoolean(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && TryGetOptionalProperty(parent, name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
            : null;

    private static JsonElement RequiredObject(JsonElement parent, string name)
    {
        var value = RequiredProperty(parent, name);
        if (value.ValueKind != JsonValueKind.Object)
            throw Failure();
        return value;
    }

    private static JsonElement RequiredProperty(JsonElement parent, string name)
    {
        if (!TryGetOptionalProperty(parent, name, out var value))
            throw Failure();
        return value;
    }

    private static bool TryGetOptionalProperty(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind != JsonValueKind.Object)
            throw Failure();

        var found = false;
        value = default;
        foreach (var property in parent.EnumerateObject())
        {
            if (!property.NameEquals(name))
                continue;
            if (found)
                throw Failure();
            found = true;
            value = property.Value;
        }
        return found;
    }

    private static string RequiredString(JsonElement parent, string name)
    {
        var value = RequiredProperty(parent, name);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text)
            throw Failure();
        return text;
    }

    private static bool RequiredBoolean(JsonElement parent, string name)
    {
        var value = RequiredProperty(parent, name);
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Failure()
        };
    }

    private static int? OptionalInt32(JsonElement parent, string name) =>
        TryGetOptionalProperty(parent, name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var result)
                ? result
                : null;

    private static int RequiredInt32(JsonElement parent, string name)
    {
        var value = RequiredProperty(parent, name);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var result))
            throw Failure();
        return result;
    }

    private static IOException Failure() => new("Docker inventory could not be verified.");
}

/// <summary>Immutable, locally scoped volume identity returned by <see cref="SupervisedDocker.VolumeAsync"/>.</summary>
/// <param name="Name">Exact Docker volume name from the verified inspect object.</param>
/// <param name="Driver">Verified volume driver; only <c>local</c> is accepted.</param>
/// <param name="Scope">Verified volume scope; only <c>local</c> is accepted.</param>
/// <param name="CreatedAt">Creation timestamp string returned by Docker.</param>
/// <param name="Mountpoint">Absolute local mountpoint, excluding comma, NUL, and line breaks.</param>
/// <remarks>Record equality compares all five verified values using their normal ordinal string equality.</remarks>
internal sealed record SupervisedVolume(string Name, string Driver, string Scope, string CreatedAt, string Mountpoint);

/// <summary>Typed identity and liveness observation returned by <see cref="SupervisedDocker.ContainerStateAsync"/>.</summary>
/// <param name="Id">Full native 64-character lowercase hexadecimal container identifier.</param>
/// <param name="Name">Exact container name without Docker inspect's leading slash.</param>
/// <param name="Running">Required container running state from the inspect result.</param>
/// <param name="Paused">Required container paused state from the inspect result.</param>
/// <param name="Restarting">Required container restarting state from the inspect result.</param>
/// <param name="HostPid">Required host process identifier from Docker.</param>
/// <param name="Status">Required nonempty human-readable Docker state status.</param>
/// <param name="ExitCode">Container exit code, when reported as an integer.</param>
internal sealed record SupervisedContainerState(string Id, string Name, bool Running, bool Paused,
    bool Restarting, int HostPid, string Status, int? ExitCode)
{
    /// <summary>Requires an exited or created container with no live process, pause, or restart in progress.</summary>
    /// <remarks>This checks the observed process state. Removal also requires verification against the recorded ownership profile.</remarks>
    /// <exception cref="IOException">The observation does not establish a definite stopped state.</exception>
    internal void RequireStoppedState()
    {
        if (Running || Paused || Restarting || HostPid != 0 || Status is not ("exited" or "created"))
            throw new IOException("Owned stopped state could not be verified.");
    }

    /// <summary>Verifies stopped state and returns the exit code when the container exited and Docker reported a code.</summary>
    /// <returns>The reported exit code, or null for a created container or an unreported exit code.</returns>
    /// <exception cref="IOException">The observation does not establish a definite stopped state.</exception>
    internal int? GetStoppedExitCode()
    {
        RequireStoppedState();
        return Status == "exited" ? ExitCode : null;
    }
}

/// <summary>Required execution settings qualified in every inspect snapshot and compared with the recorded launch profile.</summary>
/// <param name="Image">Configured image reference from <c>Config.Image</c>.</param>
/// <param name="ImageId">Native image identifier from Docker's top-level <c>Image</c> field.</param>
/// <param name="PidMode">Host PID mode, including the empty default value.</param>
/// <param name="NetworkMode">Host network mode.</param>
/// <param name="Init">Host init setting, with missing or null represented as false.</param>
/// <param name="RestartPolicy">Restart policy name from the host configuration.</param>
/// <param name="Privileged">Whether Docker reports privileged mode.</param>
/// <param name="ReadonlyRoot">Whether Docker reports a read-only root filesystem.</param>
/// <param name="User">Configured container user from <c>Config.User</c>.</param>
internal sealed record SupervisedContainerExecutionSettings(string Image, string ImageId, string PidMode,
    string NetworkMode, bool Init, string RestartPolicy, bool Privileged, bool ReadonlyRoot, string User);

/// <summary>Pairs the state and required execution profile read from the same Docker inspect object.</summary>
/// <param name="State">The exact container's detached identity and liveness observation.</param>
/// <param name="Profile">The observed profile fields to compare with the recorded launch intent.</param>
internal sealed record SupervisedContainerInventory(SupervisedContainerState State, SupervisedContainerProfileProof Profile);

/// <summary>Typed Docker details used for recorded-profile verification.</summary>
internal sealed record SupervisedContainerProfileProof(SupervisedContainerExecutionSettings Execution,
    string[]? CapAdd, string?[] CapDrop, string?[] SecurityOptions, long ProcessLimit, long MemoryBytes,
    int DeviceCount, SupervisedObservedMount[] Mounts, SupervisedObservedPortBinding[] PortBindings);

/// <summary>Typed details for one Docker mount.</summary>
internal sealed record SupervisedObservedMount(string? Type, string? Source, string? Name, string? Destination, bool? Writable);

/// <summary>One entry in Docker's port-binding object.</summary>
internal sealed record SupervisedObservedPortBinding(string Name, SupervisedObservedPortMapping[]? Mappings);

/// <summary>One host address and port returned for a container port.</summary>
internal sealed record SupervisedObservedPortMapping(string? HostIp, string? HostPort);
