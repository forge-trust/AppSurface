namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Defines the exact v3 report profile identifiers accepted across coverage policy writers.</summary>
/// <remarks>
/// The supported identifiers are <c>coverlet-collector-cobertura-v1</c> and
/// <c>coverlet-collector-cobertura-async-v1</c>. <see cref="IsSupported(string?)"/> compares them ordinally.
/// </remarks>
internal static class CoverageFanInReportProfileContract
{
    /// <summary>The original Coverlet collector Cobertura v3 report profile identifier.</summary>
    internal const string CoverletCobertura = "coverlet-collector-cobertura-v1";

    /// <summary>The async-paired Coverlet collector Cobertura v3 report profile identifier.</summary>
    internal const string CoverletCoberturaAsync = "coverlet-collector-cobertura-async-v1";

    /// <summary>Checks whether a profile identifier exactly matches a supported v3 identifier.</summary>
    /// <param name="profileId">The identifier to check.</param>
    /// <returns><see langword="true"/> only for one of the two supported identifiers.</returns>
    internal static bool IsSupported(string? profileId) =>
        StringComparer.Ordinal.Equals(profileId, CoverletCobertura)
        || StringComparer.Ordinal.Equals(profileId, CoverletCoberturaAsync);
}
