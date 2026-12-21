using System.Diagnostics;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Creates bounded temporary filesystem fixtures for cleanup-command tests.</summary>
internal sealed class TestDirectory(string path) : IDisposable, IAsyncDisposable
{
    private const int WindowsSharingViolation = unchecked((int)0x80070020);

    /// <summary>Gets the physical temporary-directory path.</summary>
    public string Path { get; } = path;

    /// <summary>Creates an empty temporary directory for one cleanup-command test.</summary>
    public static TestDirectory Create()
    {
        var path = System.IO.Path.Join(System.IO.Path.GetTempPath(), "appsurface-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return new TestDirectory(path);
    }

    /// <summary>Creates and returns a directory below the temporary root.</summary>
    public string CreateDirectory(string relativePath)
    {
        var path = TestPathUtils.PathUnder(Path, relativePath);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Writes and returns a file below the temporary root.</summary>
    public string WriteFile(string relativePath, string contents)
    {
        var path = TestPathUtils.PathUnder(Path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        return path;
    }

    /// <summary>Removes the temporary root after the test completes.</summary>
    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            if (OperatingSystem.IsWindows())
            {
                // Git stores loose objects as read-only files on Windows. Normalize only
                // owned fixture files; linked entries are never followed during cleanup.
                foreach (var file in Directory.EnumerateFiles(Path, "*", new EnumerationOptions
                { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            }
            Directory.Delete(Path, recursive: true);
        }
    }

    /// <summary>Removes the temporary root, allowing time for a process that used it to finish exiting.</summary>
    /// <remarks>
    /// Use <c>await using</c> when the test, or the code it calls, can kill a child process that works in this directory,
    /// such as a Git probe that hits its deadline or output limit. Otherwise <see cref="Dispose"/> is enough.
    /// </remarks>
    public ValueTask DisposeAsync() => DisposeAsync(waitForRetry: null);

    /// <summary>Removes the temporary root, retrying Windows sharing violations for up to five seconds.</summary>
    /// <param name="waitForRetry">Replaces the 100 ms wait before each retry.</param>
    /// <remarks>
    /// A process can hold its working directory or an open file briefly after its command ends or is killed. Any other
    /// failure, or a violation that outlasts the limit, fails the test.
    /// </remarks>
    internal async ValueTask DisposeAsync(Func<Task>? waitForRetry)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                Dispose();
                return;
            }
            catch (IOException exception) when (OperatingSystem.IsWindows()
                && exception.HResult == WindowsSharingViolation
                && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5))
            {
                await (waitForRetry?.Invoke() ?? Task.Delay(TimeSpan.FromMilliseconds(100)));
            }
        }
    }
}

/// <summary>Creates symbolic-link fixtures or reports when the current test environment lacks link support.</summary>
internal static class TestFileSystem
{
    /// <summary>Writes fixture metadata with private ownership at creation while preserving an existing file's descriptor.</summary>
    internal static void WritePrivateFile(string path, string contents)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(contents);
        if (File.Exists(path)) File.WriteAllBytes(path, bytes);
        else
        {
            using var parent = ForgeTrust.AppSurface.Evidence.Coverage.CoverageRunOutputLease.AcquireArtifactDirectory(
                System.IO.Path.GetDirectoryName(path)!, false, true)!;
            using var output = parent.OpenArtifactFile(System.IO.Path.GetFileName(path), true);
            output.Write(bytes);
            output.Flush(true);
        }
    }

    /// <summary>Creates a directory link or explicitly skips the test when the filesystem does not support it.</summary>
    public static void CreateDirectoryLinkOrSkip(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            throw Xunit.Sdk.SkipException.ForSkip($"Symbolic link creation is not available in this environment ({exception.GetType().Name}).");
        }
    }

    /// <summary>Creates a file link or explicitly skips the test when the filesystem does not support it.</summary>
    public static void CreateFileLinkOrSkip(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            throw Xunit.Sdk.SkipException.ForSkip($"Symbolic link creation is not available in this environment ({exception.GetType().Name}).");
        }
    }
}
