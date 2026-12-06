namespace ForgeTrust.AppSurface.Docs.Tests;

/// <summary>
/// Coordinates temporary test-directory cleanup with the host-disposal task that owns it.
/// </summary>
internal static class AppSurfaceDocsTestDirectoryCleanup
{
    /// <summary>
    /// Deletes a fixture directory after host disposal settles, including when disposal faults.
    /// </summary>
    internal static async Task DeleteAfterHostDisposalAsync(Task hostDisposal, string directoryPath)
    {
        try
        {
            await hostDisposal.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The caller observes the host-disposal failure independently.
        }

        Directory.Delete(directoryPath, recursive: true);
    }

    /// <summary>
    /// Waits for disposal and cleanup while retaining the disposal failure or watchdog timeout.
    /// </summary>
    internal static async Task WaitForHostDisposalAndCleanupAsync(
        Task hostDisposal,
        Task directoryCleanup,
        TimeSpan watchdog)
    {
        try
        {
            await hostDisposal.WaitAsync(watchdog).ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (hostDisposal.IsCompleted)
            {
                await ObserveCleanupAsync(directoryCleanup).ConfigureAwait(false);
            }
            else
            {
                _ = ObserveCleanupAsync(directoryCleanup);
            }

            throw;
        }

        await directoryCleanup.ConfigureAwait(false);
    }

    /// <summary>
    /// Observes deferred cleanup without replacing the test failure that triggered it.
    /// </summary>
    internal static async Task ObserveCleanupAsync(Task directoryCleanup)
    {
        try
        {
            await directoryCleanup.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The caller is already reporting a disposal or test failure.
        }
    }
}
