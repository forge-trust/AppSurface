using Microsoft.Playwright;

namespace ForgeTrust.RazorWire.IntegrationTests;

/// <summary>Coordinates Chromium provisioning for the test process.</summary>
internal static class PlaywrightBrowserInstaller
{
    private static readonly SemaphoreSlim InstallLock = new(1, 1);
    private static readonly HashSet<string> InstalledBrowserPaths = new(StringComparer.Ordinal);

    /// <summary>
    /// Installs Chromium once for each configured browser path. Graphite may skip installation
    /// when the Chromium executable is already present.
    /// </summary>
    internal static async Task EnsureChromiumInstalledAsync(bool skipIfPreinstalled = false)
    {
        await InstallLock.WaitAsync();
        try
        {
            var browserPath = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH") ?? string.Empty;
            if (InstalledBrowserPaths.Contains(browserPath))
            {
                return;
            }

            if (skipIfPreinstalled)
            {
                using var playwright = await Playwright.CreateAsync();
                if (File.Exists(playwright.Chromium.ExecutablePath))
                {
                    // Other callers still require the full install command to run.
                    return;
                }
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
