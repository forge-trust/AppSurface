using Microsoft.Playwright;

namespace ForgeTrust.RazorWire.IntegrationTests;

/// <summary>Coordinates Chromium provisioning for the test process.</summary>
internal static class PlaywrightBrowserInstaller
{
    private static readonly SemaphoreSlim InstallLock = new(1, 1);
    private static readonly HashSet<string> InstalledBrowserPaths = new(StringComparer.Ordinal);

    /// <summary>
    /// Installs Chromium and its headless shell once per browser path in this process. A concurrent
    /// installer can publish the full browser executable before the headless shell is available.
    /// </summary>
    internal static async Task EnsureChromiumInstalledAsync()
    {
        await InstallLock.WaitAsync();
        try
        {
            var browserPath = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH") ?? string.Empty;
            if (InstalledBrowserPaths.Contains(browserPath))
            {
                return;
            }

            var exitCode = Microsoft.Playwright.Program.Main(["install", "chromium"]);
            if (exitCode != 0)
            {
                throw new InvalidOperationException($"Playwright browser install failed with exit code {exitCode}.");
            }

            InstalledBrowserPaths.Add(browserPath);
        }
        finally
        {
            InstallLock.Release();
        }
    }
}
