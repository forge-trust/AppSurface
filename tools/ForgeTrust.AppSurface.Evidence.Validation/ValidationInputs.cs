namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Checks path inputs shared by the validation commands before any output is written.</summary>
internal static class ValidationInputs
{
    /// <summary>Returns the full output path, rejecting a path that already holds caller data.</summary>
    /// <exception cref="ValidationUsageException">A file or directory already exists at the path.</exception>
    internal static string FreshOutput(string path)
    {
        var output = Path.GetFullPath(path);
        if (Directory.Exists(output) || File.Exists(output)) throw new ValidationUsageException("--output must be fresh; the path already exists.");
        return output;
    }

    /// <summary>Returns the full path of an existing SDK host.</summary>
    /// <remarks>Relative paths are accepted here. <see cref="DotnetHost"/> owns discovery when the host is optional.</remarks>
    /// <exception cref="ValidationUsageException">The host does not exist.</exception>
    internal static string ExistingHost(string path)
    {
        var dotnet = Path.GetFullPath(path);
        if (!File.Exists(dotnet)) throw new ValidationUsageException("--dotnet must name an existing .NET host.");
        return dotnet;
    }

    /// <summary>Returns the installed coverage CLI path, or null when the source CLI should be used.</summary>
    /// <exception cref="ValidationUsageException">The path is relative or does not exist.</exception>
    internal static string? InstalledCoverageCli(string? path)
    {
        if (path is null) return null;
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new ValidationUsageException("--coverage-cli must be an existing absolute executable.");
        return Path.GetFullPath(path);
    }

    /// <summary>Returns a conditionally required option value.</summary>
    /// <param name="value">The bound value, or null when omitted.</param>
    /// <param name="option">The option name, including its leading dashes.</param>
    /// <exception cref="ValidationUsageException">The value is missing or blank.</exception>
    internal static string Required(string? value, string option) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw new ValidationUsageException($"{option} requires a nonblank value.");
}
