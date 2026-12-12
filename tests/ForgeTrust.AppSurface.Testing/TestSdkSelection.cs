namespace ForgeTrust.AppSurface.Testing;

using System.Diagnostics;
using System.Text.Json;

/// <summary>Applies and inspects the repository's .NET SDK selection for test subprocesses.</summary>
/// <remarks>
/// The repository <c>global.json</c> rolls forward within .NET 10, so a contributor host can lack the exact pinned
/// version and can also hold a newer major SDK. Tests that start <c>dotnet</c> outside the checkout must account for both.
/// </remarks>
public static class TestSdkSelection
{
    private const string FileName = "global.json";

    /// <summary>Copies the repository's <c>global.json</c> into an existing fixture directory.</summary>
    /// <param name="directory">Fixture directory at or above every subprocess working directory.</param>
    /// <remarks>
    /// Without it, a subprocess started in temporary storage selects the newest installed major SDK while inheriting
    /// MSBuild environment values from the SDK running the tests. Mixing the two makes evaluation fail.
    /// </remarks>
    /// <exception cref="IOException">The directory already has a <c>global.json</c>.</exception>
    public static void CopyTo(string directory) => File.Copy(
        TestPathUtils.PathUnder(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), FileName),
        TestPathUtils.PathUnder(directory, FileName));

    /// <summary>Reads the repository's <c>global.json</c> for fixtures that commit it as a source file.</summary>
    /// <returns>The complete file content.</returns>
    public static string ReadRepositoryConfiguration() => File.ReadAllText(
        TestPathUtils.PathUnder(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), FileName));

    /// <summary>Returns whether a .NET host has the exact SDK version pinned by the repository.</summary>
    /// <param name="dotnetHost">The host to inspect, normally from <see cref="TestDotnetHost.ResolveExisting()"/>.</param>
    /// <returns><see langword="true"/> for the exact version only; a newer SDK that satisfies roll-forward does not count.</returns>
    /// <exception cref="InvalidOperationException">The host could not list its SDKs.</exception>
    public static bool HasPinnedSdk(string dotnetHost)
    {
        using var configuration = JsonDocument.Parse(ReadRepositoryConfiguration());
        var version = configuration.RootElement.GetProperty("sdk").GetProperty("version").GetString();
        var start = new ProcessStartInfo(dotnetHost) { UseShellExecute = false, RedirectStandardOutput = true };
        start.ArgumentList.Add("--list-sdks");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The .NET host did not start.");
        var installed = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0
            ? ContainsSdk(installed, version!)
            : throw new InvalidOperationException($"The .NET host could not list its SDKs (exit code {process.ExitCode}).");
    }

    /// <summary>Finds an exact version in <c>dotnet --list-sdks</c> output.</summary>
    /// <param name="installedSdks">Lines in the form <c>version [directory]</c>.</param>
    /// <param name="version">The complete version to find.</param>
    /// <returns>Whether a line lists exactly that version, excluding prereleases and longer versions.</returns>
    internal static bool ContainsSdk(string installedSdks, string version) =>
        installedSdks.Split('\n').Any(line => line.StartsWith($"{version} [", StringComparison.Ordinal));
}
