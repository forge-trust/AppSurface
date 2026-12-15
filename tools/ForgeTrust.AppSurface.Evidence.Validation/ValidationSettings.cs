namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Explicit candidate and workspace inputs for the repository's native acceptance journeys.</summary>
/// <param name="RepositoryRoot">Checkout containing this validation suite.</param>
/// <param name="PackagePath">Candidate CLI nupkg that must be installed and verified.</param>
/// <param name="PackageVersion">Exact candidate version; no floating package selection.</param>
/// <param name="ExpectedSourceCommit">Trusted candidate source commit checked against package metadata.</param>
/// <param name="DotnetPath">Explicit SDK host executable.</param>
/// <param name="ScratchParent">Existing parent for freshly owned workspace leases.</param>
/// <param name="EvidenceDirectory">Fresh caller-owned durable output outside scratch.</param>
/// <param name="MaximumScratchBytes">Per-producer logical scratch budget.</param>
/// <param name="MinimumFreeBytes">Free-space floor checked before and during commands.</param>
/// <param name="Consumer">Optional pinned external consumer; null selects the checked-in fixture.</param>
internal sealed record ValidationSettings(
    string RepositoryRoot,
    string PackagePath,
    string PackageVersion,
    string ExpectedSourceCommit,
    string DotnetPath,
    string ScratchParent,
    string EvidenceDirectory,
    long MaximumScratchBytes = ValidationSettings.DefaultMaximumScratchBytes,
    long MinimumFreeBytes = ValidationSettings.DefaultMinimumFreeBytes,
    ConsumerValidationOptions? Consumer = null)
{
    /// <summary>Default per-producer scratch budget: 2 GiB.</summary>
    internal const long DefaultMaximumScratchBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Default free-space floor: 1 GiB.</summary>
    internal const long DefaultMinimumFreeBytes = 1024L * 1024 * 1024;
}
