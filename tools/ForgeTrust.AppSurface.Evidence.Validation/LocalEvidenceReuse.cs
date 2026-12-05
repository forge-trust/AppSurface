using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Checks whether the same worktree still holds the exact archive of a previously verified pass.</summary>
/// <remarks>
/// The caller holds the worktree lock. The receipt lives in worktree Git metadata, so a copied ZIP alone
/// cannot authorize reuse. Its digest covers the entire archive after the normal gate and archive verification.
/// </remarks>
/// <param name="controlDirectory">The directory holding the lock and receipts in worktree Git metadata.</param>
/// <param name="archivePath">The default latest successful archive in this worktree.</param>
/// <param name="hashArchiveAsync">Optional archive hash operation for testing file replacement while the handle is retained.</param>
internal sealed class LocalEvidenceReuse(string controlDirectory, string archivePath,
    Func<Stream, CancellationToken, Task<string>>? hashArchiveAsync = null)
{
    private const int MaximumReceiptBytes = 4096;
    private readonly string _receiptPath = PathUtils.PathUnder(controlDirectory, "latest-pass.json");
    private readonly string _revokedPath = PathUtils.PathUnder(controlDirectory, "latest-pass.revoked");
    private readonly Func<Stream, CancellationToken, Task<string>> _hashArchiveAsync = hashArchiveAsync ?? ValidationProof.HashAsync;

    /// <summary>Describes whether reuse was admitted and why a fresh run may be required.</summary>
    internal enum Decision
    {
        Reused,
        ForcedFresh,
        InputsChanged,
        InputsUnavailable,
        SdkUnavailable,
        ProofMissing,
        ProofUnusable,
    }

    /// <summary>Admits the last verified pass or invalidates its receipt before a fresh execution.</summary>
    /// <param name="inputs">The current repository and selected validation inputs.</param>
    /// <param name="forceFresh">Whether to execute the checks regardless of a matching prior pass.</param>
    /// <param name="settlement">Tracks cleanup of identity probes.</param>
    /// <param name="verifySourceAsync">Checks the pinned source and policy before admitting the retained archive.</param>
    /// <param name="token">Cancels the reuse check.</param>
    /// <returns>The reuse decision and the observed input snapshot.</returns>
    internal async Task<(Decision Decision, LocalEvidenceInputFingerprint.Snapshot Inputs)> BeginAsync(LocalEvidenceInputFingerprint.Inputs inputs,
        bool forceFresh, RepositoryCommandSettlement settlement, Func<CancellationToken, Task> verifySourceAsync, CancellationToken token)
    {
        var snapshot = await LocalEvidenceInputFingerprint.CaptureAsync(inputs, settlement, token);
        Decision decision;
        if (forceFresh)
        {
            decision = Decision.ForcedFresh;
        }
        else if (snapshot.Digest is not { } digest)
        {
            decision = ToDecision(snapshot.Reason);
        }
        else if (ReadMatchingReceipt(digest, token, out decision) is { } candidate)
        {
            snapshot = await LocalEvidenceInputFingerprint.CaptureAsync(inputs, settlement, token);
            if (snapshot.Digest == digest)
            {
                await verifySourceAsync(token);
                decision = await VerifyRetainedPassAsync(candidate, token);
                if (decision == Decision.Reused)
                    return (decision, snapshot);
            }
            else
            {
                decision = snapshot.Digest is null ? ToDecision(snapshot.Reason) : Decision.InputsChanged;
            }
        }

        Invalidate();
        return (decision, snapshot);
    }

    private static Decision ToDecision(LocalEvidenceInputFingerprint.UnavailableReason reason) => reason switch
    {
        LocalEvidenceInputFingerprint.UnavailableReason.ComparisonChanged => Decision.InputsChanged,
        LocalEvidenceInputFingerprint.UnavailableReason.SdkUnavailable => Decision.SdkUnavailable,
        _ => Decision.InputsUnavailable,
    };

    private Receipt? ReadMatchingReceipt(string inputDigest, CancellationToken cancellationToken, out Decision miss)
    {
        miss = Decision.ProofUnusable;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsRevoked())
                return null;

            RepositoryEvidenceOutputLayout.RequirePlainPath(_receiptPath);
            using var receiptStream = LocalEvidenceInputFile.Open(_receiptPath, out _);
            var bytes = ValidationProof.ReadBoundedBytes(receiptStream, MaximumReceiptBytes, cancellationToken);
            var receipt = EvidenceCanonicalJson.Deserialize<Receipt>(bytes.Span);
            if (receipt.InputDigest == inputDigest)
                return receipt;

            miss = Decision.InputsChanged;
            return null;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            miss = Decision.ProofMissing;
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<Decision> VerifyRetainedPassAsync(Receipt candidate, CancellationToken cancellationToken)
    {
        // Recheck the receipt after the input probes, then hash the archive as the final admission check.
        var current = ReadMatchingReceipt(candidate.InputDigest, cancellationToken, out var miss);
        if (current is null)
            return miss;
        if (current != candidate)
            return Decision.ProofUnusable;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            RepositoryEvidenceOutputLayout.RequirePlainPath(archivePath);
            await using var archiveStream = LocalEvidenceInputFile.Open(archivePath, out _);
            var originalState = CoverageRunOutputLease.GetArtifactObjectState(archiveStream.SafeFileHandle);
            if (current.ArchiveDigest != await _hashArchiveAsync(archiveStream, cancellationToken))
                return Decision.ProofUnusable;

            // A rename can leave the hashed handle readable while the retained path names a different file.
            cancellationToken.ThrowIfCancellationRequested();
            RepositoryEvidenceOutputLayout.RequirePlainPath(archivePath);
            await using var namedArchive = LocalEvidenceInputFile.Open(archivePath, out _);
            return CoverageRunOutputLease.GetArtifactObjectState(namedArchive.SafeFileHandle) == originalState
                ? Decision.Reused
                : Decision.ProofUnusable;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Decision.ProofMissing;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            return Decision.ProofUnusable;
        }
    }

    private void Invalidate()
    {
        try
        {
            File.Delete(_receiptPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An occupied receipt path must not block validation or let a stale receipt become usable again.
            if (!IsRevoked())
            {
                using var marker = new FileStream(_revokedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
        }
    }

    private bool IsRevoked()
    {
        try
        {
            File.GetAttributes(_revokedPath);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Records the verified archive digest after successful publication. A write failure leaves proof available.</summary>
    /// <param name="inputDigest">The execution identity confirmed both before and after running the producers.</param>
    /// <param name="archiveDigest">The digest calculated after staged archive verification.</param>
    internal void RecordSuccess(string inputDigest, string archiveDigest)
    {
        try
        {
            using (var stream = new FileStream(_receiptPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(EvidenceCanonicalJson.Serialize(new Receipt(inputDigest, archiveDigest)));
            File.Delete(_revokedPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            RepositoryEvidenceOutputMessages.ReportFileFailure("Could not record the local evidence reuse receipt: " + exception.Message);
        }
    }

    private sealed record Receipt(string InputDigest, string ArchiveDigest);
}
