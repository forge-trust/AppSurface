namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Shared failure filtering and reverse-order disposal for retained supervisor resources.</summary>
internal static class SupervisionCleanup
{
    /// <summary>Excludes process-level failures from recoverable diagnostics and close handling.</summary>
    internal static bool Recoverable(Exception error) =>
        error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    /// <summary>Retains a single account close task before releasing its dispatch outside the owner's lock.</summary>
    /// <param name="gate">The lock already protecting the owner's resource and disposal state.</param>
    /// <param name="retained">Storage for the original task, including cancellation or failure.</param>
    /// <param name="register">Performs the original precheck and registers a task whose first await is the supplied dispatch.</param>
    /// <remarks>The first caller selects the cleanup token. Reentry joins that task without replacing its deadline.
    /// A rejected synchronous precheck publishes nothing. No native operation can start until dispatch.</remarks>
    internal static Task StartCloseOnce(object gate, ref Task? retained, Func<Task, Task> register)
    {
        var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task execution;
        lock (gate)
        {
            if (retained is not null) return retained;
            execution = register(dispatch.Task);
            retained = execution;
        }
        dispatch.SetResult();
        return execution;
    }

    /// <summary>Unwinds handles in reverse acquisition order even after a recoverable close fault.</summary>
    internal static bool CloseInReverse(IEnumerable<IDisposable> handles)
    {
        var success = true;
        foreach (var handle in handles.Reverse())
        {
            try { handle.Dispose(); }
            catch (Exception error) when (Recoverable(error)) { success = false; }
        }
        return success;
    }
}
