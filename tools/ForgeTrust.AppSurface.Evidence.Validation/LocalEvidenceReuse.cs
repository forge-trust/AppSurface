using System.Text.Json;
using ForgeTrust.AppSurface.Core;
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
    /// <param name="captureInputsAsync">Captures current validation inputs anew on each call.</param>
    /// <param name="forceFresh">Whether to execute the checks regardless of a matching prior pass.</param>
    /// <param name="verifySourceAsync">Checks the pinned source and policy before admitting the retained archive.</param>
    /// <param name="token">Cancels the reuse check.</param>
    /// <param name="beforeInvalidate">Admits fresh execution on a miss. A refusal leaves the prior receipt intact.</param>
    /// <returns>The reuse decision and the latest input snapshot, which supplies the starting inputs for a fresh run on a miss.</returns>
    internal async Task<(Decision Decision, LocalEvidenceInputFingerprint.Snapshot Inputs)> BeginAsync(
        Func<CancellationToken, Task<LocalEvidenceInputFingerprint.Snapshot>> captureInputsAsync,
        bool forceFresh, Func<CancellationToken, Task> verifySourceAsync, CancellationToken token, Action? beforeInvalidate = null)
    {
        var snapshot = await captureInputsAsync(token);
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
            var recheck = await RecheckInputsAsync(token);
            snapshot = recheck.Inputs;
            if (recheck.Miss is { } inputMiss)
            {
                decision = inputMiss;
            }
            else
            {
                (decision, snapshot) = await VerifyRetainedPassAsync(candidate, snapshot, VerifySourceAndInputsAsync, token);
                if (decision == Decision.Reused)
                    return (decision, snapshot);
            }

            async Task<(Decision? Miss, LocalEvidenceInputFingerprint.Snapshot Inputs)> VerifySourceAndInputsAsync(CancellationToken cancellationToken)
            {
                await verifySourceAsync(cancellationToken);
                return await RecheckInputsAsync(cancellationToken);
            }

            async Task<(Decision? Miss, LocalEvidenceInputFingerprint.Snapshot Inputs)> RecheckInputsAsync(CancellationToken cancellationToken)
            {
                var observed = await captureInputsAsync(cancellationToken);
                if (observed.Digest is null)
                    return (ToDecision(observed.Reason), observed);

                return (observed.Digest == digest ? null : Decision.InputsChanged, observed);
            }
        }

        beforeInvalidate?.Invoke();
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

    private async Task<(Decision Decision, LocalEvidenceInputFingerprint.Snapshot Inputs)> VerifyRetainedPassAsync(
        Receipt candidate, LocalEvidenceInputFingerprint.Snapshot checkedInputs,
        Func<CancellationToken, Task<(Decision? Miss, LocalEvidenceInputFingerprint.Snapshot Inputs)>> verifySourceAndInputsAsync,
        CancellationToken cancellationToken)
    {
        if (CheckRetainedReceipt(candidate, cancellationToken) is { } initialMiss)
            return (initialMiss, checkedInputs);

        FileStream? archive = null;
        try
        {
            CoverageArtifactObjectState originalState;
            try
            {
                archive = OpenArchive(cancellationToken);
                originalState = CoverageRunOutputLease.GetArtifactObjectState(archive.SafeFileHandle);
                if (candidate.ArchiveDigest != await _hashArchiveAsync(archive, cancellationToken))
                    return (Decision.ProofUnusable, checkedInputs);
            }
            catch (Exception exception) when (IsArchiveReadFailure(exception))
            {
                return (ArchiveReadMiss(exception), checkedInputs);
            }

            // Keep the hashed archive open while verifying source and inputs, outside the archive error handling.
            var recheck = await verifySourceAndInputsAsync(cancellationToken);
            var decision = recheck.Miss
                ?? CheckRetainedReceipt(candidate, cancellationToken)
                ?? ConfirmArchiveBinding(originalState, cancellationToken);
            return (decision, recheck.Inputs);
        }
        finally
        {
            if (archive is not null)
                await archive.DisposeAsync();
        }
    }

    private Decision? CheckRetainedReceipt(Receipt candidate, CancellationToken cancellationToken)
    {
        var current = ReadMatchingReceipt(candidate.InputDigest, cancellationToken, out var miss);
        if (current is null)
            return miss;
        return current == candidate ? null : Decision.ProofUnusable;
    }

    private Decision ConfirmArchiveBinding(CoverageArtifactObjectState originalState, CancellationToken cancellationToken)
    {
        try
        {
            // A rename can leave the hashed handle readable while the retained path names a different file.
            using var namedArchive = OpenArchive(cancellationToken);
            return CoverageRunOutputLease.GetArtifactObjectState(namedArchive.SafeFileHandle) == originalState
                ? Decision.Reused
                : Decision.ProofUnusable;
        }
        catch (Exception exception) when (IsArchiveReadFailure(exception))
        {
            return ArchiveReadMiss(exception);
        }
    }

    private FileStream OpenArchive(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RepositoryEvidenceOutputLayout.RequirePlainPath(archivePath);
        return LocalEvidenceInputFile.Open(archivePath, out _);
    }

    private static bool IsArchiveReadFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException;

    private static Decision ArchiveReadMiss(Exception exception) =>
        exception is FileNotFoundException or DirectoryNotFoundException ? Decision.ProofMissing : Decision.ProofUnusable;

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
