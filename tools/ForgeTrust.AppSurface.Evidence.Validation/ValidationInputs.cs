namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Checks option values that commands, requests and workflows share, such as paths, lanes, events, versions and revisions.</summary>
/// <remarks>
/// Each method rejects an invalid value with a message that names its option. <see cref="DotnetHost"/> owns every
/// <c>--dotnet</c> check. Rules that combine options belong to the request, such as <see cref="RepositoryEvidenceRequest.Validate"/>.
/// </remarks>
internal static class ValidationInputs
{
    /// <summary>Returns the full output path, rejecting a path that already holds caller data.</summary>
    /// <exception cref="ValidationUsageException">A file or directory already exists at the path.</exception>
    internal static string FreshOutput(string path)
    {
        var output = Path.GetFullPath(path);
        if (Directory.Exists(output) || File.Exists(output)) throw ExistingOutput();
        return output;
    }

    /// <summary>Reports the same output collision during argument validation, planning and exclusive publication.</summary>
    /// <returns>A fresh usage exception for the caller to throw at the point of detection.</returns>
    internal static ValidationUsageException ExistingOutput() => new("--output must be fresh; the path already exists.");

    /// <summary>Returns the installed coverage CLI path, or null when the source CLI should be used.</summary>
    /// <exception cref="ValidationUsageException">The path is relative or does not exist.</exception>
    internal static string? InstalledCoverageCli(string? path)
    {
        if (path is null) return null;
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new ValidationUsageException("--coverage-cli must be an existing absolute executable.");
        return Path.GetFullPath(path);
    }

    /// <summary>Returns a supported execution lane.</summary>
    /// <exception cref="ValidationUsageException">The lane is not all, native, coverage or packages.</exception>
    internal static string Scope(string scope) => scope is "all" or "native" or "coverage" or "packages" ? scope
        : throw new ValidationUsageException("--scope must be all, native, coverage or packages.");

    /// <summary>Checks that the repository-wide coverage gate is forced only on the coverage lane.</summary>
    /// <param name="fullCoverage">Whether the gate is forced.</param>
    /// <param name="scope">The selected execution lane.</param>
    /// <exception cref="ValidationUsageException">The gate is forced on another lane.</exception>
    internal static void FullCoverage(bool fullCoverage, string scope)
    {
        if (fullCoverage && scope != "coverage") throw new ValidationUsageException("--full-coverage requires --scope coverage.");
    }

    /// <summary>Returns an event name that change collection supports.</summary>
    /// <exception cref="ValidationUsageException">The event is not pull_request, push or workflow_dispatch.</exception>
    internal static string EventName(string name) => name is "pull_request" or "push" or "workflow_dispatch" ? name
        : throw new ValidationUsageException("--event-name must be pull_request, push or workflow_dispatch.");

    /// <summary>Returns a candidate version with the syntax that packed feeds support.</summary>
    /// <exception cref="ValidationUsageException">The version is blank, too long or contains an unsupported character.</exception>
    internal static string CandidateVersion(string version) => PackedCandidateIdentity.IsVersion(version) ? version
        : throw new ValidationUsageException("--version must be a valid candidate package version.");

    /// <summary>Returns a full candidate source commit.</summary>
    /// <exception cref="ValidationUsageException">The commit is not 40 or 64 hexadecimal characters.</exception>
    internal static string CandidateCommit(string commit) => FullCommit(commit, "--source-commit");

    /// <summary>Returns a full commit ID.</summary>
    /// <param name="commit">The supplied commit.</param>
    /// <param name="option">The option name, including its leading dashes.</param>
    /// <exception cref="ValidationUsageException">The commit is not 40 or 64 hexadecimal characters.</exception>
    internal static string FullCommit(string commit, string option) => PackedCandidateIdentity.IsSourceCommit(commit) ? commit
        : throw new ValidationUsageException($"{option} must be a full hexadecimal commit.");

    /// <summary>Returns a revision that Git cannot read as an option. It does not check that the revision exists.</summary>
    /// <param name="revision">The supplied commit or ref.</param>
    /// <param name="option">The option name, including its leading dashes.</param>
    /// <exception cref="ValidationUsageException">The revision is blank, starts with a dash or contains a control character.</exception>
    internal static string Revision(string revision, string option) =>
        !string.IsNullOrWhiteSpace(revision) && !revision.StartsWith('-') && !revision.Any(char.IsControl) ? revision
            : throw new ValidationUsageException($"{option} must name a revision and must not start with a dash.");

    /// <summary>Returns the full path of an optional option, or null when it is omitted.</summary>
    /// <param name="value">The bound value, or null when omitted.</param>
    /// <param name="option">The option name, including its leading dashes.</param>
    /// <exception cref="ValidationUsageException">The value is present but blank.</exception>
    internal static string? OptionalPath(string? value, string option) =>
        value is null ? null : Path.GetFullPath(Required(value, option));

    /// <summary>Returns a conditionally required option value.</summary>
    /// <param name="value">The bound value, or null when omitted.</param>
    /// <param name="option">The option name, including its leading dashes.</param>
    /// <exception cref="ValidationUsageException">The value is missing or blank.</exception>
    internal static string Required(string? value, string option) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw new ValidationUsageException($"{option} requires a nonblank value.");
}
