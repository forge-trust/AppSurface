using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Creates bounded temporary filesystem fixtures for cleanup-command tests.</summary>
internal sealed class TestDirectory(string path) : IDisposable
{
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
    /// <remarks>
    /// A process killed by the test can keep its working directory open briefly on Windows, so deletion is retried there
    /// for up to 10 seconds. A directory that is still in use after that fails the test.
    /// </remarks>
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
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    Directory.Delete(Path, recursive: true);
                    return;
                }
                catch (IOException) when (OperatingSystem.IsWindows() && elapsed.Elapsed < TimeSpan.FromSeconds(10))
                {
                    Thread.Sleep(50);
                }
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
