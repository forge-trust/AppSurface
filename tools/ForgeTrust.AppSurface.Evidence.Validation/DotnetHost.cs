using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Locates the .NET host used by repository validator commands.</summary>
internal static class DotnetHost
{
    /// <summary>Resolves the explicit host or discovers one from <c>DOTNET_HOST_PATH</c> and then <c>PATH</c>.</summary>
    /// <param name="selected">An explicit absolute host path, or null to search the environment.</param>
    /// <returns>An absolute path to an existing host.</returns>
    /// <exception cref="ValidationUsageException">The explicit path is invalid or no existing host can be found.</exception>
    /// <remarks>Relative and empty search entries use the invoking directory so the host stays valid in child working directories.</remarks>
    internal static string Resolve(string? selected)
    {
        if (selected is not null)
        {
            if (!Path.IsPathFullyQualified(selected) || !File.Exists(selected))
                throw new ValidationUsageException("--dotnet must name an absolute existing dotnet host.");
            return selected;
        }

        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(host) && Path.IsPathFullyQualified(host) && File.Exists(host))
            return host;

        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var searchPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var entry in searchPath.Split(Path.PathSeparator))
        {
            var directory = entry.Length == 0 ? Directory.GetCurrentDirectory() : entry;
            if (!Directory.Exists(directory))
                continue;

            var candidate = PathUtils.PathUnder(Path.GetFullPath(directory), executable);
            if (File.Exists(candidate))
                return candidate;
        }

        throw new ValidationUsageException("Could not locate dotnet; supply --dotnet with an absolute host path.");
    }
}
