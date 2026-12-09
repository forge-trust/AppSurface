namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Defines the qualified collector package and the contract versions that require its exact version.</summary>
internal static class QualifiedCoverageCollectorPolicy
{
    /// <summary>The package ID emitted in native coverage inventories.</summary>
    internal const string PackageId = "coverlet.collector";

    /// <summary>The qualified collector version required by contract version 3.</summary>
    internal const string Version = "10.0.1";

    /// <summary>Returns the exact collector version required by a contract, or <see langword="null"/> when unpinned.</summary>
    internal static string? RequiredVersionForContract(int contractVersion)
        => contractVersion == 3 ? Version : null;
}
