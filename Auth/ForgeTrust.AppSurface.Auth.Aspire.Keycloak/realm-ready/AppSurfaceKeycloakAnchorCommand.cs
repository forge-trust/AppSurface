using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Runs the worker anchor's owner fence and, when configured, sealed credential custody.</summary>
internal static class AppSurfaceKeycloakAnchorCommand
{
    private const int OwnerFenceExitCode = 71;

    /// <summary>The maximum size of the anchor's private JSON declaration.</summary>
    internal const int MaximumAnchorDeclarationBytes = KeycloakWorkerProtocol.MaximumSerializedMemoryAnchorInputBytes;

    /// <summary>Holds the owner fence and, for a confidential client, the same-run sealed capture.</summary>
    /// <remarks>A null input path selects a credential-free fence. In that mode only the listening marker is written.</remarks>
    /// <param name="inputPath">The owner-only credential declaration, or null for a credential-free fence.</param>
    /// <param name="readyPath">The path for the client reference and the associated listening marker.</param>
    /// <param name="token">The cancellation token supplied by the dispatcher.</param>
    /// <param name="ownerFence">The heartbeat port and required owner, when fencing is enabled.</param>
    /// <param name="standardError">The safe diagnostic writer.</param>
    /// <returns>The anchor process exit code.</returns>
    /// <exception cref="PlatformNotSupportedException">The worker process is outside Linux ARM64.</exception>
    internal static Task<int> RunAsync(string? inputPath, string readyPath, CancellationToken token,
        (int Port, string OwnerId)? ownerFence, TextWriter standardError)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new PlatformNotSupportedException();

        return HoldAnchorCoreAsync(inputPath, readyPath, token, ownerFence, CreateNativeAnchorCapture, standardError);
    }

    /// <summary>Coordinates anchor capture custody and metadata publication without invoking native capture operations.</summary>
    /// <param name="inputPath">The private same-run declaration path, or null for a fence without credentials.</param>
    /// <param name="readyPath">The path for the metadata-only reference and listening marker.</param>
    /// <param name="token">Cancels publication or the unfenced idle lifetime.</param>
    /// <param name="ownerFence">The local heartbeat port and required owner identifier, or null for an unfenced worker.</param>
    /// <param name="createCapture">Creates disposable custody and returns its metadata-only reference.</param>
    /// <param name="standardError">The safe publication and owner-loss diagnostic writer.</param>
    /// <param name="createInitialFenceDeadline">Optional deadline factory forwarded to the owner fence.</param>
    /// <param name="exitProcess">Optional process exit callback forwarded to the owner fence.</param>
    /// <param name="publishReference">Optional deterministic publication seam used to prove acknowledgement ordering.</param>
    /// <param name="ownerListener">Optional already-bound loopback listener for focused tests; production binds its validated port.</param>
    /// <returns>The worker's owner-fence or cancellation exit code.</returns>
    internal static async Task<int> HoldAnchorCoreAsync(
        string? inputPath,
        string readyPath,
        CancellationToken token,
        (int Port, string OwnerId)? ownerFence,
        Func<KeycloakMemoryAnchorInput, (IDisposable Custody, KeycloakClientCredentialReference Reference)> createCapture,
        TextWriter standardError,
        Func<Action, IDisposable>? createInitialFenceDeadline = null,
        Action<int>? exitProcess = null,
        Func<string, KeycloakClientCredentialReference, CancellationToken, TextWriter, Task>? publishReference = null,
        TcpListener? ownerListener = null)
    {
        (IDisposable Custody, KeycloakClientCredentialReference Reference)? custody = null;
        try
        {
            if (ownerFence is not { } fence)
            {
                await PrepareCaptureAsync(token);

                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                return 0;
            }

            return await RunOwnerFenceAsync(readyPath, fence.Port, fence.OwnerId, token, standardError, PrepareCaptureAsync,
                createInitialFenceDeadline, exitProcess, ownerListener);
        }
        finally { custody?.Custody.Dispose(); }

        async Task PrepareCaptureAsync(CancellationToken captureToken)
        {
            if (inputPath is null) return;
            var declaration = ReadAnchorDeclaration(inputPath, ownerFence?.OwnerId);
            custody = createCapture(declaration);
            await (publishReference ?? WriteAnchorReferenceAsync)(readyPath, custody.Value.Reference, captureToken, standardError);
        }
    }

    /// <summary>Coordinates one task-scoped owner connection without invoking native capture operations.</summary>
    /// <remarks>
    /// Production worker modes reach this method through <see cref="RunAsync"/>, which enforces Linux ARM64.
    /// The initial owner fence retains its fixed twelve-second deadline. A test can supply deterministic deadline
    /// and process-exit callbacks or a pre-bound test listener. Production uses the fixed heartbeat protocol.
    /// </remarks>
    /// <param name="readyPath">The worker's ready-reference path, used to publish the listening marker.</param>
    /// <param name="ownerPort">The local TCP port reserved for the owner heartbeat.</param>
    /// <param name="expectedOwner">The GUID-N owner identifier required by every heartbeat frame.</param>
    /// <param name="cancellationToken">Cancels acceptance, preparation, acknowledgement, or monitoring.</param>
    /// <param name="standardError">The safe owner-loss diagnostic writer.</param>
    /// <param name="prepareBeforeAcknowledgement">Optional same-run capture and reference publication performed after owner acceptance.</param>
    /// <param name="createInitialFenceDeadline">Optional deadline factory for deterministic tests. Production uses the fixed twelve-second timer.</param>
    /// <param name="exitProcess">Optional process exit action. Production exits with status 71 if the initial fence expires.</param>
    /// <param name="ownerListener">Optional already-bound loopback listener for focused tests; production binds its validated port.</param>
    /// <returns>71 when the accepted owner connection is lost or the initial fence expires.</returns>
    internal static async Task<int> RunOwnerFenceAsync(
        string readyPath,
        int ownerPort,
        string expectedOwner,
        CancellationToken cancellationToken,
        TextWriter standardError,
        Func<CancellationToken, Task>? prepareBeforeAcknowledgement = null,
        Func<Action, IDisposable>? createInitialFenceDeadline = null,
        Action<int>? exitProcess = null,
        TcpListener? ownerListener = null)
    {
        const int TimerArmed = 0;
        const int TimerExpired = 1;
        const int TimerDisarmed = 2;

        using var ownerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var initialFenceTimerState = TimerArmed;
        void ExpireInitialFence()
        {
            if (Interlocked.CompareExchange(ref initialFenceTimerState, TimerExpired, TimerArmed) != TimerArmed) return;
            if (exitProcess is null)
            {
                Environment.Exit(OwnerFenceExitCode);
                return;
            }

            exitProcess(OwnerFenceExitCode);
            ownerCancellation.Cancel();
        }

        using var initialFence = (createInitialFenceDeadline ?? StartInitialFenceDeadline)(ExpireInitialFence);
        try
        {
            var listenerReady = () => File.WriteAllText(KeycloakWorkerProtocol.ListeningMarkerPath(readyPath), expectedOwner);
            var heartbeatTask = ownerListener is null
                ? KeycloakOwnerHeartbeat.AcceptAsync(ownerPort, expectedOwner, ownerCancellation.Token, listenerReady)
                : KeycloakOwnerHeartbeat.AcceptAsync(ownerListener, expectedOwner,
                    KeycloakWorkerProtocol.OwnerHeartbeatOperationTimeout, ownerCancellation.Token, listenerReady);
            await using var heartbeat = await heartbeatTask;
            if (prepareBeforeAcknowledgement is not null)
                await prepareBeforeAcknowledgement(ownerCancellation.Token);
            if (Interlocked.CompareExchange(ref initialFenceTimerState, TimerDisarmed, TimerArmed) != TimerArmed)
                throw new TimeoutException();
            await heartbeat.AcknowledgeAsync(ownerCancellation.Token);
            await heartbeat.WaitForLossAsync(ownerCancellation.Token);
            standardError.WriteLine("AppSurface Keycloak owner connection lost; namespace fencing.");
            return OwnerFenceExitCode;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref initialFenceTimerState) == TimerExpired)
        {
            return OwnerFenceExitCode;
        }
    }

    private static IDisposable StartInitialFenceDeadline(Action onExpired)
    {
        // A blocked initial capture/publication cannot keep an unacknowledged namespace alive indefinitely.
        // Exit, rather than FailFast, avoids requesting a diagnostic dump of private memory.
        return new Timer(_ => onExpired(), null, TimeSpan.FromSeconds(12), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Reads and validates the bounded Unix anchor declaration without creating native credential custody.</summary>
    /// <param name="inputPath">The declaration path, which must be nonlinked and owner-only.</param>
    /// <param name="expectedOwner">The required run identifier, or null when the declaration is not owner-fenced.</param>
    /// <returns>The in-process declaration used immediately by the Linux native capture path.</returns>
    /// <exception cref="InvalidDataException">The file is linked, has unsafe permissions or bounds, or names another owner.</exception>
    /// <exception cref="JsonException">The declaration JSON is malformed.</exception>
    /// <exception cref="PlatformNotSupportedException">The current platform does not provide Unix file permissions.</exception>
    internal static KeycloakMemoryAnchorInput ReadAnchorDeclaration(string inputPath, string? expectedOwner)
    {
        var declaration = AppSurfaceKeycloakWorkerInputs.ReadProtectedJson<KeycloakMemoryAnchorInput>(
            inputPath, MaximumAnchorDeclarationBytes, minimumBytes: 1,
            prohibitedModes: ~(UnixFileMode.UserRead | UnixFileMode.UserWrite));
        if (expectedOwner is not null && declaration.RunId != expectedOwner) throw new InvalidDataException();
        return declaration;
    }

    [SupportedOSPlatform("linux")]
    private static (IDisposable, KeycloakClientCredentialReference) CreateNativeAnchorCapture(KeycloakMemoryAnchorInput declaration)
    {
        var capture = KeycloakClientCredentialMemoryCapture.CreateForOwnerLifetime(
            declaration.RunId, new Uri(declaration.Authority), declaration.ClientId, declaration.ClientSecret);
        return (capture, capture.Reference);
    }

    /// <summary>Publishes only sealed-capture metadata through a create-new, owner-readable Unix file.</summary>
    /// <param name="referencePath">The path reserved for the immutable ready reference.</param>
    /// <param name="reference">The metadata-only reference; it contains no client credential.</param>
    /// <param name="token">Cancels publication before file creation or during the write.</param>
    /// <param name="standardError">The safe completion diagnostic writer.</param>
    /// <exception cref="IOException">The destination already exists or cannot be written.</exception>
    /// <exception cref="InvalidDataException">The serialized reference exceeds the worker's reference-file budget.</exception>
    /// <exception cref="PlatformNotSupportedException">The current platform does not provide Unix file permissions.</exception>
    internal static async Task WriteAnchorReferenceAsync(
        string referencePath,
        KeycloakClientCredentialReference reference,
        CancellationToken token,
        TextWriter standardError)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();

        var bytes = JsonSerializer.SerializeToUtf8Bytes(reference);
        if (bytes.Length > KeycloakWorkerProtocol.MaximumSerializedCredentialReferenceBytes)
            throw new InvalidDataException("The serialized client credential reference exceeds its byte budget.");
        token.ThrowIfCancellationRequested();

        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        };
        using (var output = new FileStream(referencePath, options))
        {
            await output.WriteAsync(bytes, token);
            output.Flush(flushToDisk: true);
        }
        File.SetUnixFileMode(referencePath, UnixFileMode.UserRead);
        standardError.WriteLine("AppSurface Keycloak sealed-memory anchor ready.");
    }
}
