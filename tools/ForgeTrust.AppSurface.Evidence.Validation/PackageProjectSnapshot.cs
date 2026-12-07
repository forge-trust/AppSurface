namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Records the package project inventory required to finalize local evidence.</summary>
internal readonly struct PackageProjectSnapshot
{
    /// <summary>Reports a package verification failure whose diagnostic is safe to retain.</summary>
    internal sealed class VerificationException(string diagnostic)
        : InvalidOperationException(ValidationProof.ContractFailurePrefix + diagnostic)
    {
        internal string Diagnostic { get; } = diagnostic;
    }

    private enum CaptureState
    {
        NotSelected,
        Captured,
        Unavailable,
    }

    private readonly CaptureState _state;

    private PackageProjectSnapshot(CaptureState state, string? digest,
        LocalEvidenceInputFingerprint.UnavailableReason reason = LocalEvidenceInputFingerprint.UnavailableReason.None,
        string? diagnosticPath = null)
    {
        _state = state;
        Digest = digest;
        Reason = reason;
        DiagnosticPath = diagnosticPath;
    }

    /// <summary>The validation plan does not select package checks.</summary>
    internal static PackageProjectSnapshot NotSelected => default;

    /// <summary>The plan requires package checks but the project inventory could not be captured.</summary>
    internal static PackageProjectSnapshot Unavailable(LocalEvidenceInputFingerprint.UnavailableReason reason, string? diagnosticPath = null) =>
        new(CaptureState.Unavailable, null, reason, diagnosticPath);

    /// <summary>Creates a snapshot with a verified digest of the inventoried package projects.</summary>
    /// <param name="digest">The digest of project paths and contents.</param>
    internal static PackageProjectSnapshot Captured(string digest) => new(CaptureState.Captured, digest);

    /// <summary>The captured digest used to decide whether a previous pass can be reused.</summary>
    internal string? Digest { get; }

    /// <summary>The reason a required inventory could not be captured.</summary>
    internal LocalEvidenceInputFingerprint.UnavailableReason Reason { get; }

    /// <summary>The sanitized worktree-relative path of the failed input, when available.</summary>
    internal string? DiagnosticPath { get; }

    /// <summary>Whether package state must be verified before finalizing the claim.</summary>
    internal bool IsRequired => _state != CaptureState.NotSelected;

    /// <summary>Whether the initial inventory can be compared with a final inventory.</summary>
    internal bool IsCaptured => _state == CaptureState.Captured;

    /// <summary>Requires matching project inventories before and after execution.</summary>
    /// <param name="current">The package state observed during finalization.</param>
    internal void Verify(PackageProjectSnapshot current)
    {
        if (!IsRequired)
            return;

        if (!IsCaptured)
        {
            throw new VerificationException("local package project inputs could not be captured before evidence." + FailureDetail()
                + " Resolve the input capture problem and rerun.");
        }

        if (!current.IsCaptured || Digest != current.Digest)
        {
            throw new VerificationException("local package project inputs changed or could not be verified during evidence." + current.FailureDetail()
                + " Rerun from the current input state.");
        }
    }

    private string FailureDetail() =>
        RepositoryEvidenceOutputMessages.DescribeInventoryFailure(Reason, DiagnosticPath) is { } detail ? " " + detail : string.Empty;
}
