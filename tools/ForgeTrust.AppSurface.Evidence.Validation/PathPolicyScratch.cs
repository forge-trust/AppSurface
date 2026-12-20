namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Owns a path-policy SDK working directory until its operation has settled.</summary>
internal static class PathPolicyScratch
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private static readonly int[] RetryDelaysMilliseconds = [50, 100, 200];

    /// <summary>Runs a snapshot scan or SDK query in a fresh directory and removes it before returning.</summary>
    /// <typeparam name="T">Result of the operation.</typeparam>
    /// <param name="prefix">Directory name prefix under the system temporary directory.</param>
    /// <param name="run">Operation that joins all SDK work before completing, including on cancellation.</param>
    /// <returns>The operation result after successful cleanup.</returns>
    internal static Task<T> RunAsync<T>(string prefix, Func<DirectoryInfo, Task<T>> run)
    {
        var directory = Directory.CreateTempSubdirectory(prefix);
        return RunWithCleanupAsync(() => run(directory), () => directory.Delete(recursive: true), OperatingSystem.IsWindows());
    }

    /// <summary>Separates operation failures from errors removing the owned scratch directory.</summary>
    /// <typeparam name="T">Result of the operation.</typeparam>
    /// <param name="run">Work to execute once.</param>
    /// <param name="delete">Removes only the directory owned by this operation.</param>
    /// <param name="windows">Enables handling of Windows sharing and lock violations.</param>
    /// <returns>The operation result after successful cleanup.</returns>
    /// <remarks>
    /// A cancelled SDK worker can briefly retain a handle after its parent exits. Only deletion gets
    /// three additional attempts, with 350 ms of total backoff. A persistent filesystem error fails
    /// a completed operation, or is reported separately if the operation already failed or was cancelled.
    /// </remarks>
    internal static async Task<T> RunWithCleanupAsync<T>(Func<Task<T>> run, Action delete, bool windows)
    {
        var failed = false;
        try
        {
            return await run().ConfigureAwait(false);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            try
            {
                await DeleteAsync(delete, windows).ConfigureAwait(false);
            }
            catch (Exception error) when (failed && error is IOException or UnauthorizedAccessException)
            {
                RepositoryEvidenceOutputMessages.ReportFileFailure(
                    $"Path policy scratch cleanup failed: {PathPolicyVerifier.SafeText(error.Message)}");
            }
        }
    }

    private static async Task DeleteAsync(Action delete, bool windows)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                delete();
                return;
            }
            catch (IOException error) when (windows && attempt < RetryDelaysMilliseconds.Length
                && error.HResult is SharingViolation or LockViolation)
            {
                await Task.Delay(RetryDelaysMilliseconds[attempt], CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
