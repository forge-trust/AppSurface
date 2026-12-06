using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Planner;

/// <summary>Changed paths and SHA-256 bound to one strictly decoded copy of a unified patch.</summary>
/// <remarks>Parse before checking for changed paths so malformed input retains its patch diagnostic.</remarks>
internal sealed class EvidenceParsedPatch
{
    /// <summary>Copies, decodes, and parses bounded patch bytes once.</summary>
    /// <param name="bytes">Exact patch bytes, which may be empty so the caller can report missing selectors.</param>
    /// <exception cref="EvidencePlanningException">The patch is oversized, malformed UTF-8, or has invalid patch headers.</exception>
    internal EvidenceParsedPatch(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > EvidencePlan.MaximumCapturedPatchBytes)
        {
            throw InvalidPatch();
        }

        var snapshot = bytes.ToArray();
        var text = EvidenceUnifiedDiffReader.DecodeUtf8(snapshot);
        IsBlank = string.IsNullOrWhiteSpace(text);
        ChangedPaths = IsBlank ? [] : Array.AsReadOnly(EvidenceUnifiedDiffReader.Read(text).ToArray());
        Sha256 = EvidenceDigest.Sha256(snapshot);
    }

    /// <summary>Gets the paths as decoded from Git headers, before policy path normalization.</summary>
    internal IReadOnlyList<NormalizedDiffPath> ChangedPaths { get; }

    /// <summary>Gets the lowercase SHA-256 of the exact captured bytes.</summary>
    internal string Sha256 { get; }

    private bool IsBlank { get; }

    /// <summary>Rejects empty and whitespace-only content before binding it to a plan.</summary>
    /// <remarks>A nonblank patch can accompany explicit paths even if it contains no path headers.</remarks>
    internal void RequireContent()
    {
        if (IsBlank)
        {
            throw InvalidPatch();
        }
    }

    private static EvidencePlanningException InvalidPatch() => new(
        "ASEVD101", "Evidence planning requires a bounded, nonempty patch.",
        "Provide a unified patch no larger than 20 MiB, or plan from explicit paths only.");
}
