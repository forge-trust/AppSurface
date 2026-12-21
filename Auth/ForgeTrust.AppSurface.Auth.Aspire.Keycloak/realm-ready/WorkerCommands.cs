using System.Globalization;
using System.Runtime.InteropServices;
using CliFx;
using CliFx.Activation;
using CliFx.Binding;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Auth.Keycloak;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Owns the streams, cancellation and result of one isolated Console dispatch.</summary>
/// <remarks>Usage errors leave the default silent failure intact. Only asynchronous modes install signal handlers.</remarks>
internal sealed class WorkerInvocation(
    string volumeRoot,
    TextWriter output,
    TextWriter error,
    CancellationToken cancellationToken,
    Func<CancellationToken, Task<int>> baseline,
    Func<KeycloakReconcileCommand, CancellationToken, Task<int>> reconcile)
{
    /// <summary>Gets the fixed mount or a test-owned substitute. It cannot be selected by arguments.</summary>
    internal string VolumeRoot { get; } = volumeRoot;

    /// <summary>Gets the JSON-only volume metadata stream.</summary>
    internal TextWriter Output { get; } = output;

    /// <summary>Gets the stream for safe worker diagnostics.</summary>
    internal TextWriter Error { get; } = error;

    /// <summary>Gets the protocol status, including failures distinct from CliFx usage errors.</summary>
    internal int ExitCode { get; private set; } = 1;

    /// <summary>Identifies runtime failures that must bypass the worker's ordinary command diagnostics.</summary>
    /// <remarks>Other exceptions can contain credentials or private paths. Report only the command's safe message.</remarks>
    internal static bool IsProcessFatal(Exception error) =>
        error is OutOfMemoryException or StackOverflowException or AccessViolationException;

    /// <summary>Records the result of a synchronous volume operation.</summary>
    internal ValueTask Complete(int status)
    {
        ExitCode = status;
        return default;
    }

    /// <summary>Runs legacy readiness under its original two-minute budget.</summary>
    internal ValueTask CheckAsync() => RunAsync(baseline, TimeSpan.FromSeconds(120));

    /// <summary>Runs configured reconciliation under the budget shared with the host.</summary>
    internal ValueTask ReconcileAsync(KeycloakReconcileCommand request) =>
        RunAsync(token => reconcile(request, token), KeycloakWorkerProtocol.ReconciliationTimeout);

    /// <summary>Holds the anchor until cancellation or owner loss. A missing input selects a credential-free fence.</summary>
    internal ValueTask AnchorAsync(string? input, string ready, (int? Port, string OwnerId)? fence = null) =>
        RunAsync(token => AppSurfaceKeycloakAnchorCommand.RunAsync(input, ready, token,
            fence is { } owner ? (owner.Port ?? throw new InvalidDataException(), owner.OwnerId) : null, Error));

    private async ValueTask RunAsync(Func<CancellationToken, Task<int>> execute, TimeSpan? timeout = null)
    {
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout is { } budget) stop.CancelAfter(budget);
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Cancel(); });
            ConsoleCancelEventHandler interrupt = (_, e) => { e.Cancel = true; stop.Cancel(); };
            System.Console.CancelKeyPress += interrupt;
            try { ExitCode = await execute(stop.Token); }
            finally { System.Console.CancelKeyPress -= interrupt; }
        }
        catch (OperationCanceledException)
        {
            Error.WriteLine("AppSurface Keycloak realm-ready gate was cancelled.");
            ExitCode = 124;
        }
        catch (RealmBaselineException error)
        {
            Error.WriteLine("AppSurface Keycloak realm-ready gate failed. Code: " + error.Code + ".");
        }
        catch (Exception error) when (!IsProcessFatal(error))
        {
            Error.WriteLine($"AppSurface Keycloak realm-ready gate failed. Code: {KeycloakBaselineDiagnosticCodes.InvalidOptions}.");
        }
    }
}

/// <summary>Removes the single protective prefix added to every positional value before CliFx sees it.</summary>
/// <remarks>CliFx 3 treats a bare double dash as a parameter. Prefixing also protects empty and option-like paths.</remarks>
internal sealed class WorkerValueConverter : ScalarInputConverter<string>
{
    private const string Prefix = "=";

    /// <summary>Escapes one protocol value, including a value already starting with the prefix.</summary>
    internal static string Encode(string value) => Prefix + value;

    /// <summary>Restores the original text for string and numeric parameter binding.</summary>
    internal static ReadOnlySpan<char> Decode(string? value) => value.AsSpan(Prefix.Length);

    /// <inheritdoc />
    public override string Convert(string? rawValue) => Decode(rawValue).ToString();
}

/// <summary>Admits the legacy unsigned UID syntax. Zero is reserved and fails silently before any native call.</summary>
internal sealed class VolumeUidConverter : ScalarInputConverter<uint>
{
    /// <inheritdoc />
    public override uint Convert(string? rawValue) => uint.TryParse(WorkerValueConverter.Decode(rawValue), out var uid) ? uid : 0;
}

/// <summary>Checks the legacy environment-only baseline.</summary>
[Command("realm-ready")]
internal sealed partial class RealmReadyCommand(WorkerInvocation worker) : ICommand
{
    /// <inheritdoc />
    public ValueTask ExecuteAsync(IConsole console) => worker.CheckAsync();
}

/// <summary>Binds the public declaration, protected bindings and receipt in host order.</summary>
[Command("reconcile")]
internal sealed partial class ReconcileCommand(WorkerInvocation worker) : ICommand
{
    [CommandParameter(0, Converter = typeof(WorkerValueConverter))] public required string Desired { get; set; }
    [CommandParameter(1, Converter = typeof(WorkerValueConverter))] public required string Bindings { get; set; }
    [CommandParameter(2, Converter = typeof(WorkerValueConverter))] public required string Result { get; set; }

    /// <inheritdoc />
    public ValueTask ExecuteAsync(IConsole console) => worker.ReconcileAsync(new(Desired, Bindings, Result));
}

/// <summary>Publishes the legacy unfenced reference from an owner-only declaration.</summary>
[Command("memory-anchor")]
internal sealed partial class MemoryAnchorCommand(WorkerInvocation worker) : ICommand
{
    [CommandParameter(0, Converter = typeof(WorkerValueConverter))] public required string Input { get; set; }
    [CommandParameter(1, Converter = typeof(WorkerValueConverter))] public required string Ready { get; set; }

    /// <inheritdoc />
    public ValueTask ExecuteAsync(IConsole console) => worker.AnchorAsync(Input, Ready);
}

/// <summary>Preserves the invariant port syntax. A malformed port needs the worker diagnostic after arity checks.</summary>
internal sealed class FencePortConverter : ScalarInputConverter<int?>
{
    /// <inheritdoc />
    public override int? Convert(string? rawValue) =>
        int.TryParse(WorkerValueConverter.Decode(rawValue), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ? port : null;
}

/// <summary>Holds the namespace for the specified owner without capturing a credential.</summary>
[Command("owner-fence")]
internal sealed partial class OwnerFenceCommand(WorkerInvocation worker) : ICommand
{
    [CommandParameter(0, Converter = typeof(WorkerValueConverter))] public required string Ready { get; set; }
    [CommandParameter(1, Converter = typeof(FencePortConverter))] public required int? Port { get; set; }
    [CommandParameter(2, Converter = typeof(WorkerValueConverter))] public required string OwnerId { get; set; }

    /// <inheritdoc />
    public ValueTask ExecuteAsync(IConsole console) => worker.AnchorAsync(null, Ready, (Port, OwnerId));
}

/// <summary>Holds sealed credential custody for the named owner.</summary>
[Command("fenced-memory-anchor")]
internal sealed partial class FencedMemoryAnchorCommand(WorkerInvocation worker) : ICommand
{
    [CommandParameter(0, Converter = typeof(WorkerValueConverter))] public required string Input { get; set; }
    [CommandParameter(1, Converter = typeof(WorkerValueConverter))] public required string Ready { get; set; }
    [CommandParameter(2, Converter = typeof(FencePortConverter))] public required int? Port { get; set; }
    [CommandParameter(3, Converter = typeof(WorkerValueConverter))] public required string OwnerId { get; set; }

    /// <inheritdoc />
    public ValueTask ExecuteAsync(IConsole console) => worker.AnchorAsync(Input, Ready, (Port, OwnerId));
}

/// <summary>Emits the mounted root identity as a single JSON line.</summary>
[Command("volume-incarnation")]
internal sealed partial class VolumeIncarnationCommand(WorkerInvocation worker) : ICommand
{
    /// <inheritdoc />
    public ValueTask ExecuteAsync(IConsole console) => worker.Complete(AppSurfaceKeycloakVolumeCommands.ReadIncarnation(
        worker.VolumeRoot, worker.Output, worker.Error, KeycloakVolumeIncarnation.Read));
}

/// <summary>Emits root ownership and optional pinned database ownership as a single JSON line.</summary>
[Command("volume-ownership")]
internal sealed partial class VolumeOwnershipCommand(WorkerInvocation worker) : ICommand
{
    /// <inheritdoc />
    public ValueTask ExecuteAsync(IConsole console) => worker.Complete(AppSurfaceKeycloakVolumeCommands.ReadOwnership(
        worker.VolumeRoot, worker.Output, worker.Error, KeycloakVolumeIncarnation.ReadOwnership,
        KeycloakVolumeIncarnation.ReadPinnedDatabaseOwnership));
}

/// <summary>Initializes an empty volume. Only legacy fixtures omit the observed root JSON.</summary>
[Command("initialize-volume")]
internal sealed partial class InitializeVolumeCommand(WorkerInvocation worker) : ICommand
{
    [CommandParameter(0, Converter = typeof(VolumeUidConverter))] public required uint Uid { get; set; }
    [CommandParameter(1, Converter = typeof(WorkerValueConverter))] public string? ExpectedRoot { get; set; }

    /// <inheritdoc />
    public ValueTask ExecuteAsync(IConsole console) => worker.Complete(AppSurfaceKeycloakVolumeCommands.RunInitializeVolumeCommand(
        worker.VolumeRoot, Uid, worker.Error, AppSurfaceKeycloakVolumeCommands.InitializeNativeVolume, ExpectedRoot));
}
