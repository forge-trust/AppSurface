namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>Handles best-effort harvest diagnostics and identifies failures that bypass recovery.</summary>
internal static class AppSurfaceDocsHarvestDiagnostics
{
    /// <summary>Queues a best-effort warning independently of work completion and cleanup.</summary>
    /// <param name="logger">The logger that receives the warning.</param>
    /// <param name="error">The exception associated with the warning, if any.</param>
    /// <param name="writeWarning">The warning to write. Use a static callback to avoid retaining the work owner.</param>
    internal static void QueueWarning(ILogger logger, Exception? error, Action<ILogger, Exception?> writeWarning)
    {
        // Keep deferred diagnostics independent of the caller's ambient context.
        using var flow = ExecutionContext.IsFlowSuppressed()
            ? (AsyncFlowControl?)null
            : ExecutionContext.SuppressFlow();
        _ = Task.Run(() => LogSafely(() => writeWarning(logger, error)));
    }

    /// <summary>Writes a harvest diagnostic without allowing a nonfatal logging failure to interrupt the operation.</summary>
    /// <param name="log">The diagnostic to write, with its original exception and logging template.</param>
    internal static void LogSafely(Action log)
    {
        try
        {
            log();
        }
        catch (Exception ex) when (!IsProcessFatal(ex))
        {
            // Logging is best effort when handling a harvest failure.
        }
    }

    /// <summary>Classifies process-level failures that bypass harvest recovery throughout the runtime.</summary>
    /// <param name="exception">The failure observed by the harvest operation.</param>
    /// <returns>Whether the failure represents a process-level error.</returns>
    internal static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException or StackOverflowException or AccessViolationException;
}
