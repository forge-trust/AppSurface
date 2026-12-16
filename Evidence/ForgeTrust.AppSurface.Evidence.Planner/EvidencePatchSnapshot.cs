using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Planner;

/// <summary>Owns the exact bounded patch bytes and their SHA-256 for planning and execution.</summary>
/// <remarks>Reuse this snapshot when passing a patch from planning to coverage. Capture again only for a new input.</remarks>
internal sealed class EvidencePatchSnapshot
{
    private readonly byte[] _bytes;

    /// <summary>Copies caller-owned bytes and computes their digest without interpreting the patch.</summary>
    /// <param name="bytes">Exact patch bytes, including any final newline. The caller retains its original buffer.</param>
    /// <exception cref="EvidencePlanningException">The patch exceeds the 20 MiB capture limit.</exception>
    internal EvidencePatchSnapshot(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > EvidencePlan.MaximumCapturedPatchBytes)
        {
            throw InvalidPatch();
        }

        _bytes = bytes.ToArray();
        Sha256 = EvidenceDigest.Sha256(_bytes);
    }

    /// <summary>Gets the captured bytes for coverage and receipt preparation.</summary>
    internal ReadOnlyMemory<byte> Bytes => _bytes;

    /// <summary>Gets the lowercase SHA-256 of the captured bytes.</summary>
    internal string Sha256 { get; }

    /// <summary>Decodes the captured patch using the shared strict UTF-8 rules.</summary>
    /// <exception cref="EvidencePlanningException">The patch contains malformed UTF-8 (<c>ASEVD136</c>).</exception>
    internal string DecodeText() => EvidenceUnifiedDiffReader.DecodeUtf8(_bytes);

    /// <summary>Creates the diagnostic for a captured patch whose content or size cannot be used for planning.</summary>
    internal static EvidencePlanningException InvalidPatch() => new(
        "ASEVD101", "Evidence planning requires a bounded, nonempty patch.",
        "Provide a unified patch no larger than 20 MiB, or plan from explicit paths only.");
}
