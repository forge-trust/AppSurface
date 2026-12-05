using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Coverage.NativeInventory;
using ForgeTrust.AppSurface.Evidence.Contracts;

/// <summary>Names the bounded compiler outputs used by Keycloak coverage fan-in.</summary>
internal static class KeycloakCoverageCompilerInputs
{
    /// <summary>The maximum bytes per DLL or PDB in repository Keycloak coverage proofs.</summary>
    internal const int MaximumFileBytes = 1024 * 1024;

    private static readonly string[] AssemblyFileNames =
    [
        "ForgeTrust.AppSurface.Auth.Keycloak.dll",
        "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.dll",
        "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.RealmReadyWorker.dll",
    ];

    /// <summary>Returns each fixed compiler assembly filename followed by its PDB filename in handoff order.</summary>
    internal static IReadOnlyList<string> CompilerSymbolFileNames { get; } = Array.AsReadOnly(
        AssemblyFileNames.SelectMany(fileName => new[] { fileName, Path.ChangeExtension(fileName, ".pdb") }).ToArray());

    /// <summary>Pins the Keycloak policy's non-XML limit to the handoff limit used for the same symbol files.</summary>
    internal static CoverageOperationLimits ApplyFileByteLimit(CoverageOperationLimits limits) =>
        limits with { JsonBytes = MaximumFileBytes };

    /// <summary>Returns the fixed Keycloak assemblies expected in the adapter test output directory.</summary>
    internal static string[] AssemblyPaths(string directory) =>
        AssemblyFileNames
            .Select(fileName => EvidenceArtifactValidation.GetContainedPath(directory, fileName))
            .ToArray();

    /// <summary>Returns the adapter test project's output directory for the requested build configuration.</summary>
    internal static string TestOutput(string root, string configuration)
    {
        if (configuration is not ("Debug" or "Release")) throw new ArgumentException("Invalid compiler configuration.", nameof(configuration));
        return EvidenceArtifactValidation.GetContainedPath(root,
            $"{NativeCoverageProducerInventory.KeycloakAdapterTestDirectory}/bin/{configuration}/net10.0");
    }
}
