using System.ComponentModel;
using System.Security.Cryptography;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Retains the parent and fresh directory for caller-owned local evidence output.</summary>
/// <remarks>
/// The claim never removes published output. The caller must capture the completed plan before waiting,
/// verify it after admission, and retain the claim until output handling finishes. Path checks establish the
/// current binding at each check and cannot prevent an uncooperative Unix process from renaming a directory.
/// </remarks>
internal sealed class LocalEvidenceOutputClaim : IDisposable
{
    private const int MaximumEntries = 100_000;
    private const int MaximumDepth = 64;
    private readonly CoverageRunOutputLease _parent;
    private readonly CoverageRunOutputLease _directory;
    private Dictionary<string, PlanEntry>? _plan;
    private bool _disposed;

    private LocalEvidenceOutputClaim(CoverageRunOutputLease parent, CoverageRunOutputLease directory)
    {
        _parent = parent;
        _directory = directory;
    }

    /// <summary>Creates a fresh private final directory beneath a retained, link-free parent.</summary>
    /// <param name="path">The requested output directory. Missing parent directories are created as needed.</param>
    /// <param name="beforeOpen">Optional race probe after exclusive publication, before reopening the final path.</param>
    /// <param name="beforeVerify">Optional race probe after acquiring both handles, before verifying their binding.</param>
    /// <param name="beforePublish">Optional per-call observation of the pinned staging path before exclusive publication.</param>
    /// <returns>A claim that owns the directory handles without owning the output contents.</returns>
    /// <exception cref="ValidationUsageException">The final path already exists or another caller created it first.</exception>
    /// <exception cref="IOException">The parent or output cannot be safely acquired.</exception>
    internal static LocalEvidenceOutputClaim Create(string path, Action? beforeOpen = null, Action? beforeVerify = null,
        Action<string>? beforePublish = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parentPath = Path.GetDirectoryName(fullPath);
        var name = Path.GetFileName(fullPath);
        if (parentPath is null || Path.Exists(fullPath))
            throw ValidationInputs.ExistingOutput();

        var parent = CoverageRunOutputLease.AcquireArtifactDirectory(parentPath, createMissing: true,
            requirePrivate: false, allowWindowsRenameSharing: true)
            ?? throw new IOException("The local evidence output parent could not be acquired.");
        try
        {
            // Pin the object before exposing the requested name. A second private, empty
            // directory at that name must never inherit this caller's right to write.
            var stage = $".evidence-{Guid.NewGuid():N}";
            using var original = parent.CreateArtifactDirectory(stage, allowWindowsRenameSharing: true);
            var identity = PublishStage(parent, original, name, beforePublish);
            beforeOpen?.Invoke();
            var directory = CoverageRunOutputLease.AcquireArtifactDirectory(fullPath, createMissing: false, requirePrivate: true)
                ?? throw ChangedOutput();
            try
            {
                beforeVerify?.Invoke();
                parent.VerifyArtifactBinding();
                directory.VerifyArtifactBinding();
                if (directory.ArtifactDirectoryIdentity != identity || directory.EnumerateArtifactEntries(1).Count != 0)
                    throw ChangedOutput();
                return new LocalEvidenceOutputClaim(parent, directory);
            }
            catch
            {
                directory.Dispose();
                throw;
            }
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    private static string PublishStage(CoverageRunOutputLease parent, CoverageRunOutputLease original, string name,
        Action<string>? beforePublish)
    {
        var stage = Path.GetFileName(original.ArtifactDirectoryPath);
        var identity = original.ArtifactDirectoryIdentity;
        try
        {
            beforePublish?.Invoke(original.ArtifactDirectoryPath);
            parent.PublishFreshOutputDirectory(stage, name, identity);
            return identity;
        }
        catch (IOException error)
        {
            // Authorize only the still-empty, unpublished staging directory.
            try { parent.DeleteArtifactEntry(stage, maximumEntries: 1, expectedIdentity: identity); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                RepositoryEvidenceOutputMessages.ReportFileFailure($"Inspect the local evidence staging directory {stage} under {parent.ArtifactDirectoryPath}.");
            }
            if (error.InnerException is Win32Exception native)
                throw GetDirectoryCreationFailure(OperatingSystem.IsWindows(), native.NativeErrorCode);
            throw;
        }
    }

    /// <summary>Records the completed plan's directory inventory, file identities and byte digests once.</summary>
    /// <exception cref="InvalidOperationException">The plan has already been captured.</exception>
    /// <exception cref="IOException">The tree contains an unsafe entry or changes during inspection.</exception>
    internal void CapturePlan()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_plan is not null) throw new InvalidOperationException("The local evidence plan has already been captured.");
        VerifyIdentity();
        var count = 0;
        var plan = InspectDirectory(_directory, expected: null, depth: 0, ref count);
        VerifyIdentity();
        _plan = plan;
    }

    /// <summary>Checks the retained binding and the complete planned inventory and bytes after waiting.</summary>
    /// <exception cref="InvalidOperationException">No plan has been captured.</exception>
    /// <exception cref="IOException">The directory, an entry or its bytes changed or cannot be inspected safely.</exception>
    internal void VerifyPlan()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var plan = _plan ?? throw new InvalidOperationException("The local evidence plan has not been captured.");
        VerifyIdentity();
        var count = 0;
        InspectDirectory(_directory, plan, depth: 0, ref count);
        VerifyIdentity();
    }

    /// <summary>Checks that the requested parent and output still refer to the retained directory objects.</summary>
    /// <exception cref="IOException">The path was replaced, redirected or cannot be verified.</exception>
    internal void VerifyIdentity()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _parent.VerifyArtifactBinding();
        _directory.VerifyArtifactBinding();
        _parent.VerifyArtifactBinding();
    }

    /// <summary>Creates a top-level local file exclusively under the retained output, or writes to managed scratch.</summary>
    internal static async Task WriteFileAsync(LocalEvidenceOutputClaim? claim, string path, byte[] bytes, CancellationToken token)
    {
        if (claim is null)
        {
            await File.WriteAllBytesAsync(path, bytes, token);
            return;
        }

        claim.VerifyIdentity();
        await WriteNewAsync(claim._directory, Path.GetFileName(path), bytes, token);
        claim.VerifyIdentity();
    }

    /// <summary>Creates a fresh plan or proof directory and writes the initial files through its retained handle.</summary>
    internal async Task WritePlanAsync(string childName, byte[] plan, string selection, string summary, CancellationToken token)
    {
        VerifyIdentity();
        using var child = _directory.CreateArtifactDirectory(childName);
        await WriteNewAsync(child, RepositoryEvidenceOutputLayout.PlanFileName, plan, token);
        await WriteNewAsync(child, RepositoryEvidenceOutputLayout.SelectionFileName, System.Text.Encoding.UTF8.GetBytes(selection), token);
        await WriteNewAsync(child, RepositoryEvidenceOutputLayout.SummaryFileName, System.Text.Encoding.UTF8.GetBytes(summary), token);
        child.VerifyArtifactBinding();
        VerifyIdentity();
    }

    private static async Task WriteNewAsync(CoverageRunOutputLease directory, string name, byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var stream = directory.OpenArtifactFile(name, createNew: true);
        await stream.WriteAsync(bytes, token);
    }

    /// <summary>Appends a diagnostic only to an existing regular summary within the claimed proof directory.</summary>
    /// <param name="note">The completed claim or verification failure to report.</param>
    /// <remarks>Never recreate a missing file or follow a replacement path after a failed ownership check.</remarks>
    internal async Task AppendProofSummaryAsync(string note)
    {
        VerifyIdentity();
        using var proof = _directory.OpenArtifactChildDirectory(RepositoryEvidenceOutputLayout.ProofDirectoryName, requirePrivate: false)
            ?? throw ChangedOutput();
        await using var summary = proof.OpenExistingOutputForWrite(RepositoryEvidenceOutputLayout.SummaryFileName);
        VerifyIdentity();
        proof.VerifyArtifactBinding();
        summary.Seek(0, SeekOrigin.End);
        await summary.WriteAsync(System.Text.Encoding.UTF8.GetBytes(note), CancellationToken.None);
    }

    /// <summary>Maps a native directory-creation error to the caller-facing collision or I/O failure.</summary>
    /// <param name="isWindows">Whether the native error came from Windows directory creation.</param>
    /// <param name="error">The native error code returned by the directory-creation operation.</param>
    /// <returns>A usage exception for an existing destination or an I/O exception for another failure.</returns>
    /// <remarks>Windows errors 80 and 183 and Unix error 17 identify an existing destination.</remarks>
    internal static Exception GetDirectoryCreationFailure(bool isWindows, int error)
    {
        if (isWindows ? error is 80 or 183 : error == 17) return ValidationInputs.ExistingOutput();
        return new IOException("Could not claim the fresh local evidence directory.", new Win32Exception(error));
    }

    /// <summary>Rejects an inventory addition that would exceed the supported total entry count.</summary>
    /// <param name="currentCount">The number of entries already inspected, from zero through the supported maximum.</param>
    /// <param name="additionalCount">The number of entries in the next bounded enumeration.</param>
    /// <exception cref="IOException">The combined entry count exceeds the supported maximum.</exception>
    /// <remarks>The count arguments are nonnegative and come from the claim's bounded directory enumerations.</remarks>
    internal static void EnsureEntryCountWithinLimit(int currentCount, int additionalCount)
    {
        if (additionalCount > MaximumEntries - currentCount)
            throw new IOException("The local evidence plan exceeds the supported entry count.");
    }

    /// <summary>Closes the retained handles and leaves all caller-owned output untouched.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _directory.Dispose();
        _parent.Dispose();
    }

    private static Dictionary<string, PlanEntry> InspectDirectory(CoverageRunOutputLease directory,
        Dictionary<string, PlanEntry>? expected, int depth, ref int count)
    {
        if (depth > MaximumDepth) throw new IOException("The local evidence plan exceeds the supported directory depth.");
        // Ask for one extra entry so an over-limit tree fails without an unbounded enumeration.
        var entries = directory.EnumerateArtifactEntries(MaximumEntries - count + 1);
        EnsureEntryCountWithinLimit(count, entries.Count);
        count += entries.Count;
        if (expected is not null) RequireMatchingInventory(expected, entries);
        var result = new Dictionary<string, PlanEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var prior = expected?[entry.Name];
            PlanEntry current;
            if (entry.IsDirectory)
            {
                using var child = directory.OpenArtifactChildDirectory(entry.Name, requirePrivate: false)
                    ?? throw ChangedOutput();
                if (child.ArtifactDirectoryIdentity != entry.Identity) throw ChangedOutput();
                var children = InspectDirectory(child, prior?.Children, depth + 1, ref count);
                child.VerifyArtifactBinding();
                current = new PlanEntry(true, entry.Identity, 0, null, children);
            }
            else
            {
                using var file = directory.OpenArtifactFile(entry.Name, createNew: false, requirePrivate: false);
                var before = CoverageRunOutputLease.GetArtifactObjectState(file.SafeFileHandle);
                if (before.Identity != entry.Identity || prior is not null && before.Length != prior.Length)
                    throw ChangedOutput();
                var digest = SHA256.HashData(file);
                if (CoverageRunOutputLease.GetArtifactObjectState(file.SafeFileHandle) != before
                    || prior?.Digest is { } previous && !digest.AsSpan().SequenceEqual(previous))
                    throw ChangedOutput();
                current = new PlanEntry(false, entry.Identity, before.Length, digest, null);
            }
            if (!result.TryAdd(entry.Name, current)) throw ChangedOutput();
        }
        RequireMatchingInventory(result, directory.EnumerateArtifactEntries(MaximumEntries + 1));
        directory.VerifyArtifactBinding();
        return result;
    }

    // Check the same invariants at handoff and again after reading the files. Directory order can vary.
    private static void RequireMatchingInventory(Dictionary<string, PlanEntry> expected,
        IReadOnlyList<CoverageArtifactDirectoryEntry> entries)
    {
        if (entries.Count != expected.Count || entries.Any(entry =>
            !expected.TryGetValue(entry.Name, out var prior) || prior.IsDirectory != entry.IsDirectory
            || prior.Identity != entry.Identity))
            throw ChangedOutput();
    }

    private static IOException ChangedOutput() =>
        new("The local evidence output changed while it was claimed. Preserve the output and rerun with a fresh path.");

    private sealed record PlanEntry(bool IsDirectory, string Identity, long Length, byte[]? Digest,
        Dictionary<string, PlanEntry>? Children);
}
