namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Records the package project inventory required to finalize local evidence.</summary>
internal readonly struct PackageProjectSnapshot
{
    private enum CaptureState
    {
        NotSelected,
        Captured,
        Unavailable,
    }

    private readonly CaptureState _state;

    private PackageProjectSnapshot(CaptureState state, string? digest)
    {
        _state = state;
        Digest = digest;
    }

    /// <summary>The validation plan does not select package checks.</summary>
    internal static PackageProjectSnapshot NotSelected => default;

    /// <summary>The plan requires package checks but the project inventory could not be captured.</summary>
    internal static PackageProjectSnapshot Unavailable => new(CaptureState.Unavailable, null);

    /// <summary>Creates a snapshot with a verified digest of the inventoried package projects.</summary>
    /// <param name="digest">The digest of project paths and contents.</param>
    internal static PackageProjectSnapshot Captured(string digest) => new(CaptureState.Captured, digest);

    /// <summary>The captured digest used to decide whether a previous pass can be reused.</summary>
    internal string? Digest { get; }

    /// <summary>Whether package state must be verified before finalizing the claim.</summary>
    internal bool IsRequired => _state != CaptureState.NotSelected;

    /// <summary>Whether the initial inventory can be compared with a final inventory.</summary>
    internal bool IsCaptured => _state == CaptureState.Captured;

    /// <summary>Requires package checks to have matching project inventories before and after execution.</summary>
    /// <param name="current">The package state observed during finalization.</param>
    internal void Verify(PackageProjectSnapshot current)
    {
        if (!IsRequired)
            return;

        ValidationProof.Require(IsCaptured,
            "local package project inputs could not be captured before evidence. Resolve the input capture problem and rerun");
        ValidationProof.Require(current.IsCaptured && Digest == current.Digest,
            "local package project inputs changed or could not be verified during evidence. Rerun from the current input state");
    }
}
