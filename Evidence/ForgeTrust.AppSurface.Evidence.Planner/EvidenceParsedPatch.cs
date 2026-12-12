using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Planner;

/// <summary>Changed paths derived from a captured patch and bound to that snapshot's digest.</summary>
/// <remarks>Parse before checking for changed paths so malformed input retains its patch diagnostic.</remarks>
internal sealed class EvidenceParsedPatch
{
    private readonly EvidencePatchSnapshot _snapshot;
    private readonly bool _isBlank;

    /// <summary>Decodes and parses a patch already captured by the current request.</summary>
    /// <param name="snapshot">Exact captured bytes, which may be empty so the caller can report missing selectors.</param>
    /// <exception cref="EvidencePlanningException">The patch contains malformed UTF-8 or has invalid patch headers.</exception>
    internal EvidenceParsedPatch(EvidencePatchSnapshot snapshot)
    {
        _snapshot = snapshot;
        var text = snapshot.DecodeText();
        _isBlank = string.IsNullOrWhiteSpace(text);
        ChangedPaths = _isBlank ? [] : Array.AsReadOnly(EvidenceUnifiedDiffReader.Read(text).ToArray());
    }

    /// <summary>Gets the paths as decoded from Git headers, before policy path normalization.</summary>
    internal IReadOnlyList<NormalizedDiffPath> ChangedPaths { get; }

    /// <summary>Gets the lowercase SHA-256 of the exact captured bytes.</summary>
    internal string Sha256 => _snapshot.Sha256;

    /// <summary>Rejects empty and whitespace-only content before binding it to a plan.</summary>
    /// <remarks>A nonblank patch can accompany explicit paths even if it contains no path headers.</remarks>
    internal void RequireContent()
    {
        if (_isBlank)
        {
            throw EvidencePatchSnapshot.InvalidPatch();
        }
    }
}
