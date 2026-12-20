namespace ForgeTrust.RazorWire.Cli.Tests;

/// <summary>Simulates the lifetime and output of an owned export process without starting a child.</summary>
internal sealed class FakeTargetAppProcess : ITargetAppProcess
{
    /// <inheritdoc />
    public event Action<string>? OutputLineReceived;

    /// <inheritdoc />
    public event Action<string>? ErrorLineReceived;

    /// <inheritdoc />
    public event Action? Exited;

    /// <inheritdoc />
    public bool HasExited { get; private set; }

    /// <summary>Gets whether the resolver started this process.</summary>
    internal bool Started { get; private set; }

    /// <summary>Gets whether the owner disposed this process.</summary>
    internal bool Disposed { get; private set; }

    /// <summary>Gets or sets the action run when the resolver starts the process.</summary>
    internal Action? OnStart { get; set; }

    /// <summary>Gets the optional secondary failure returned by disposal after startup.</summary>
    internal Exception? DisposeException { get; init; }

    /// <inheritdoc />
    public void Start()
    {
        Started = true;
        OnStart?.Invoke();
    }

    /// <summary>Raises a standard output event.</summary>
    /// <param name="line">The line reported by the process.</param>
    internal void EmitOutput(string line) => OutputLineReceived?.Invoke(line);

    /// <summary>Raises a standard error event.</summary>
    /// <param name="line">The line reported by the process.</param>
    internal void EmitError(string line) => ErrorLineReceived?.Invoke(line);

    /// <summary>Marks the process as exited and notifies its observers.</summary>
    internal void TriggerExit()
    {
        HasExited = true;
        Exited?.Invoke();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Disposed = true;
        HasExited = true;
        return DisposeException is null ? ValueTask.CompletedTask : ValueTask.FromException(DisposeException);
    }
}
