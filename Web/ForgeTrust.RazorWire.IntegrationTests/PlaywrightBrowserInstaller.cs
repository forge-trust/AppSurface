namespace ForgeTrust.RazorWire.IntegrationTests;

/// <summary>Provisions Playwright's Chromium binaries once per test process.</summary>
internal static class PlaywrightBrowserInstaller
{
    private static readonly SemaphoreSlim InstallLock = new(1, 1);
    private static bool _chromiumInstalled;

    internal static async Task EnsureChromiumInstalledAsync()
    {
        await InstallLock.WaitAsync();
        try
        {
            if (_chromiumInstalled)
            {
                return;
            }

            var exitCode = Microsoft.Playwright.Program.Main(["install", "chromium"]);
            if (exitCode != 0)
            {
                throw new InvalidOperationException($"Playwright browser install failed with exit code {exitCode}.");
            }

            _chromiumInstalled = true;
        }
        finally
        {
            InstallLock.Release();
        }
    }
}
