namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Supplies a private handoff and observable process lifetime to the Docs CLI tests.</summary>
/// <param name="handoffPath">The receipt path exposed to the CLI.</param>
/// <param name="runId">The identity expected in the receipt.</param>
internal sealed class FakeDocsProjectHostProcess(string handoffPath, string runId = "run") : IAppSurfaceDocsProjectHostProcess
{
    /// <inheritdoc />
    public string HandoffPath { get; } = handoffPath;

    /// <summary>Gets the callback that can cancel a launch during receipt validation.</summary>
    internal Action? OnReadRunId { get; init; }

    /// <inheritdoc />
    public string RunId
    {
        get
        {
            OnReadRunId?.Invoke();
            return runId;
        }
    }

    /// <summary>Gets or sets the callback that signals when the CLI checks for early exit.</summary>
    internal Action? OnHasExitedRead { get; set; }

    /// <inheritdoc />
    public bool HasExited
    {
        get
        {
            OnHasExitedRead?.Invoke();
            return field || Disposed;
        }
        init;
    }

    /// <summary>Gets the exit wait. Preview can keep it pending until cancellation.</summary>
    internal Func<CancellationToken, Task> WaitForExit { get; init; } = _ => Task.CompletedTask;

    /// <inheritdoc />
    public Task WaitForExitAsync(CancellationToken cancellationToken) => WaitForExit(cancellationToken);

    /// <summary>Gets whether the caller attempted to dispose the process.</summary>
    internal bool Disposed { get; private set; }

    /// <summary>Gets the optional failure reported by process cleanup.</summary>
    internal Exception? DisposeException { get; init; }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return DisposeException is { } exception ? ValueTask.FromException(exception) : ValueTask.CompletedTask;
    }
}
