using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>
/// Turns a declared <c>patchLineMode</c> string into the coverage engine's <see cref="PatchLineMode"/>.
/// </summary>
/// <remarks>
/// <para>
/// This is the one parse for both the repository-wide <c>coverageGate</c> and the scoped <c>coverageScope</c>
/// declarations, so the gate request, the per-line patch targets and the scoped classifier always score a changed line
/// the same way.
/// </para>
/// <para>
/// The planner has already rejected any value other than <c>measurable</c> or <c>codecov</c> (ignoring case), so this
/// parse does not validate. Any value other than <c>codecov</c> means <see cref="PatchLineMode.Measurable"/>; a new
/// mode must be added to the planner's check and here together.
/// </para>
/// </remarks>
internal static class EvidencePatchLineMode
{
    /// <summary>Parses a planner-validated mode.</summary>
    /// <param name="value">The declared mode, compared ignoring case.</param>
    /// <returns><see cref="PatchLineMode.Codecov"/> for <c>codecov</c>; otherwise <see cref="PatchLineMode.Measurable"/>.</returns>
    public static PatchLineMode Parse(string? value) =>
        string.Equals(value, "codecov", StringComparison.OrdinalIgnoreCase) ? PatchLineMode.Codecov : PatchLineMode.Measurable;
}
