using System.Diagnostics;
using ForgeTrust.AppSurface.Testing;

/// <summary>Constructs self-launch commands for the probe's process and settlement handlers.</summary>
internal static class ProbeProcess
{
    /// <summary>Runs this probe's managed assembly through dotnet, including when the parent is a native apphost.</summary>
    /// <param name="arguments">The probe command and its arguments.</param>
    /// <returns>An unstarted process configuration.</returns>
    internal static ProcessStartInfo StartProbe(params string[] arguments)
    {
        var info = new ProcessStartInfo(TestDotnetHost.ResolveExisting())
        {
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };
        info.ArgumentList.Add(typeof(ProbeProcess).Assembly.Location);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }
}
