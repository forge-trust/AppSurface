using System.Runtime.InteropServices;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Connects process signals to the validator's cooperative cancellation token.</summary>
/// <remarks>
/// Each signal suppresses its default termination behavior, including repeated signals while cleanup runs.
/// The source remains available after handlers are unregistered because a signal may already be in flight.
/// </remarks>
internal sealed class ValidationProcessCancellation
{
    private readonly CancellationTokenSource _source = new();
    private readonly object _gate = new();
    private TaskCompletionSource? _cancellationCompleted;
    private bool _completed;
    private bool _callbackFailed;

    /// <summary>Gets the token passed to the validation command.</summary>
    internal CancellationToken Token => _source.Token;

    /// <summary>Stops accepting cancellation requests and joins any callbacks already running.</summary>
    /// <returns>Whether a cancellation callback failed.</returns>
    internal async Task<bool> CompleteAsync()
    {
        Task completion;
        lock (_gate)
        {
            _completed = true;
            completion = _cancellationCompleted?.Task ?? Task.CompletedTask;
        }

        await completion.ConfigureAwait(false);
        return _callbackFailed;
    }

    /// <summary>Suppresses the default interrupt behavior and requests cancellation.</summary>
    /// <param name="sender">The process console.</param>
    /// <param name="signal">The interrupt to handle.</param>
    internal void HandleInterrupt(object? sender, ConsoleCancelEventArgs signal)
    {
        signal.Cancel = true;
        RequestCancellation();
    }

    /// <summary>Suppresses default Unix termination and requests cancellation.</summary>
    /// <param name="signal">The signal received by the process registration.</param>
    internal void HandleTermination(PosixSignalContext signal)
    {
        signal.Cancel = true;
        RequestCancellation();
    }

    private void RequestCancellation()
    {
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_completed || _cancellationCompleted is not null) return;
            _cancellationCompleted = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // Run callbacks outside the gate so repeated signals can be suppressed while cleanup runs.
        // A callback failure must never escape the signal handler and terminate the process.
        try { _source.Cancel(); }
        catch (AggregateException) { _callbackFailed = true; }
        finally { completion.SetResult(); }
    }
}
