using System.Diagnostics;
using System.Text;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Runs bounded, read-only Docker inventory commands against an explicitly approved local socket.</summary>
/// <remarks>Failures are deliberately generic and never include command arguments, daemon output, or inspected JSON.</remarks>
internal sealed class SupervisedDocker
{
    /// <summary>Nonsecret creation receipt for a new Keycloak data volume, independent of later reuse.</summary>
    internal const string VolumeCreatorLabel = "appsurface.volume-creator";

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
    internal Task<string> DaemonAsync(CancellationToken ct) =>
        ReadInventoryAsync(async () =>
        {
            var id = await RunAsync(ct, "info", "--format", "{{.ID}}").ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl))
                throw Failure();
            return id;
        });

    /// <summary>Reads the local image identifier used in a durable container launch intent.</summary>
    /// <param name="image">The configured image reference.</param>
    /// <param name="ct">Cancellation token for the bounded Docker command.</param>
    /// <returns>The nonblank image identifier from exactly one inspect object.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled the command.</exception>
    /// <exception cref="IOException">The image identifier could not be verified.</exception>
    internal Task<string> ImageIdAsync(string image, CancellationToken ct) =>
        ReadInventoryAsync(async () =>
        {
            var json = await RunAsync(ct, "image", "inspect", image).ConfigureAwait(false);
            return SupervisedDockerInspectDecoder.ImageId(json);
        });

    /// <summary>Returns a local Docker volume only after an exact list snapshot and matching inspect.</summary>
    /// <param name="name">The exact Docker volume name to inventory.</param>
    /// <param name="ct">Cancellation token for each bounded Docker command.</param>
    /// <returns><see langword="null"/> only when the exact name is absent from a successful list snapshot.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled an inventory command.</exception>
    /// <exception cref="IOException">The list, inspection, identity, local-volume profile, or mountpoint could not be verified.</exception>
    internal Task<SupervisedVolume?> VolumeAsync(string name, CancellationToken ct) =>
        VolumeAsync(name, null, ct);

    /// <summary>Additionally requires the creator label on fresh volumes to rule out an idempotent create collision.</summary>
    /// <param name="name">Exact leased data-volume name.</param>
    /// <param name="expectedCreator">Run ID for a fresh creation. Omit when inspecting existing data.</param>
    /// <param name="ct">Cancellation token for each bounded Docker command.</param>
    /// <returns>The exact local identity, or null for a successful absent snapshot.</returns>
    /// <exception cref="IOException">Inventory or the expected creator label could not be verified.</exception>
    internal Task<SupervisedVolume?> VolumeAsync(string name, string? expectedCreator, CancellationToken ct) =>
        ReadInventoryAsync<SupervisedVolume?>(async () =>
        {
            if (!IsSupportedVolumeName(name))
                throw Failure();

            var snapshot = await RunAsync(ct, "volume", "ls", "--format", "{{.Name}}").ConfigureAwait(false);
            if (!snapshot.Split('\n', StringSplitOptions.RemoveEmptyEntries).Contains(name, StringComparer.Ordinal))
                return null;

            var json = await RunAsync(ct, "volume", "inspect", name).ConfigureAwait(false);
            return SupervisedDockerInspectDecoder.Volume(json, name, expectedCreator);
        });

    /// <summary>Lists full native identifiers for all containers attached to the exact named volume.</summary>
    /// <param name="volumeName">The exact Docker volume name whose attachments are observed.</param>
    /// <param name="ct">Cancellation token for the bounded Docker command.</param>
    /// <returns>Distinct full native container identifiers, or an empty array for a successful empty snapshot.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled the command.</exception>
    /// <exception cref="IOException">The attachment snapshot or any returned identifier could not be verified.</exception>
    internal Task<string[]> AttachmentsAsync(string volumeName, CancellationToken ct) =>
        ReadInventoryAsync(() =>
        {
            if (!IsSupportedVolumeName(volumeName))
                throw Failure();

            return ListContainerIdsAsync("volume=" + volumeName, ct);
        });

    /// <summary>Observes an acknowledged container's liveness and completion by exact name, full identifier, and run label.</summary>
    /// <param name="name">The exact Docker container name, without Docker inspect's leading slash.</param>
    /// <param name="expectedId">The required full native identifier returned by Docker.</param>
    /// <param name="expectedRun">The exact value required for the <c>appsurface.run</c> configuration label.</param>
    /// <param name="ct">Cancellation token for each bounded Docker command.</param>
    /// <returns>A detached observation, or <see langword="null"/> only when the required name and identifier are both absent.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled an inventory command.</exception>
    /// <exception cref="IOException">The name, identifier, inspect snapshot, run label, or required field shape could not be verified.</exception>
    internal Task<SupervisedContainerState?> ContainerStateAsync(
        string name, string expectedId, string expectedRun, CancellationToken ct)
    {
        if (expectedId is null) return Task.FromException<SupervisedContainerState?>(Failure());
        return InspectContainerAsync(name, expectedId, expectedRun, ct,
            (json, id) => SupervisedDockerInspectDecoder.ContainerState(json, name, id, expectedRun));
    }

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
            (json, id) => SupervisedDockerInspectDecoder.ContainerInventory(json, name, id, expectedRun));

    private Task<T?> InspectContainerAsync<T>(string name, string? expectedId, string expectedRun,
        CancellationToken ct, Func<string, string, T> decodeSnapshot)
        where T : class =>
        ReadInventoryAsync<T?>(async () =>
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
            var json = await RunAsync(ct, "inspect", id).ConfigureAwait(false);
            return decodeSnapshot(json, id);
        });

    /// <summary>Preserves cancellation and reports unverified inventory without exposing its contents.</summary>
    private static async Task<T> ReadInventoryAsync<T>(Func<Task<T>> read)
    {
        try { return await read().ConfigureAwait(false); }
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

    private static IOException Failure() => new("Docker inventory could not be verified.");
}

/// <summary>Immutable local volume identity returned by <see cref="SupervisedDocker.VolumeAsync(string, CancellationToken)"/>.</summary>
/// <param name="Name">Exact Docker volume name from the verified inspect object.</param>
/// <param name="Driver">Verified volume driver; only <c>local</c> is accepted.</param>
/// <param name="Scope">Verified volume scope; only <c>local</c> is accepted.</param>
/// <param name="CreatedAt">Creation timestamp string returned by Docker.</param>
/// <param name="Mountpoint">Absolute local mountpoint, excluding comma, NUL, and line breaks.</param>
/// <remarks>Record equality compares all verified fields, including any PostgreSQL binding, using ordinal string equality.</remarks>
internal sealed record SupervisedVolume(string Name, string Driver, string Scope, string CreatedAt, string Mountpoint)
{
    /// <summary>Creation binding on a dedicated supervised application volume. Never accept it as Keycloak data.</summary>
    public string? PostgresBinding { get; init; }
}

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
    int DeviceCount, SupervisedObservedMount[] Mounts, SupervisedObservedPortBinding[] PortBindings)
{
    /// <summary>Observed launch digest for a branded server. Raw environment variables never leave the decoder.</summary>
    internal string? BrandedLaunchDigest { get; init; }
}

/// <summary>Typed details for one Docker mount.</summary>
internal sealed record SupervisedObservedMount(string? Type, string? Source, string? Name, string? Destination, bool? Writable);

/// <summary>One entry in Docker's port-binding object.</summary>
internal sealed record SupervisedObservedPortBinding(string Name, SupervisedObservedPortMapping[]? Mappings);

/// <summary>One host address and port returned for a container port.</summary>
internal sealed record SupervisedObservedPortMapping(string? HostIp, string? HostPort);
