namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Reports a protected test that needs Unix paths or filesystem operations as skipped on Windows.</summary>
internal sealed class NonWindowsFactAttribute : FactAttribute
{
    public NonWindowsFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Requires Unix paths or filesystem operations.";
        }
    }
}

/// <summary>Applies the same Windows exclusion to data-driven protected test cases.</summary>
internal sealed class NonWindowsTheoryAttribute : TheoryAttribute
{
    public NonWindowsTheoryAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Requires Unix paths or filesystem operations.";
        }
    }
}

/// <summary>Reports a live Docker probe as skipped unless its own opt-in is enabled.</summary>
internal sealed class LiveDockerFactAttribute : FactAttribute
{
    /// <param name="setting">Environment variable that must equal 1 when the test is discovered.</param>
    public LiveDockerFactAttribute(string setting)
    {
        if (Environment.GetEnvironmentVariable(setting) != "1")
        {
            Skip = $"Set {setting}=1 to run the local pinned Docker probe.";
        }
    }
}
