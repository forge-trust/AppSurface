using ForgeTrust.AppSurface.Cli;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Allows local runs without a browser. CI must provide the browser used for capture tests.</summary>
internal sealed class ChromeFactAttribute : FactAttribute
{
    public ChromeFactAttribute()
    {
        try
        {
            CardBrowser.Discover(null);
        }
        catch (InvalidOperationException exception) when (Environment.GetEnvironmentVariable("CI") != "true")
        {
            Skip = exception.Message;
        }
    }
}
