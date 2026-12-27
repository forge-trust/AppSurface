using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Reports older managed workspaces and records one managed invocation under the worktree lock.</summary>
/// <remarks>
/// Only the current lease may dispose its workspace. Records are diagnostic data, never proof of settlement
/// or permission to delete a directory. A crash can leave an incomplete last line or an orphaned record.
/// </remarks>
internal sealed class LocalEvidenceLifecycle : IDisposable
{
    private readonly string _path;
    private readonly Stream _stream;
    private bool _writeFailed;
    private bool _removed;

    private LocalEvidenceLifecycle(string path, Stream stream)
    {
        _path = path;
        _stream = stream;
    }

    /// <summary>Creates a fresh journal before the validator starts a command. Never opens an earlier journal for writing.</summary>
    /// <param name="control">The checked per-worktree Git control directory.</param>
    /// <param name="workspace">The newly allocated workspace directory.</param>
    /// <param name="operation">The local execution or planning operation.</param>
    internal static LocalEvidenceLifecycle Start(string control, string workspace, string operation) =>
        Start(control, workspace, operation, OpenJournal);

    /// <summary>Creates a journal using the supplied stream opener for deterministic storage-failure handling.</summary>
    /// <remarks>The lifecycle owns and disposes the returned stream. The standard overload uses a restrictive create-new file and flushes each record to disk.</remarks>
    /// <param name="control">The checked per-worktree Git control directory.</param>
    /// <param name="workspace">The newly allocated workspace directory.</param>
    /// <param name="operation">The local execution or planning operation.</param>
    /// <param name="openStream">Opens the journal path for recording.</param>
    internal static LocalEvidenceLifecycle Start(string control, string workspace, string operation, Func<string, Stream> openStream)
    {
        ArgumentNullException.ThrowIfNull(openStream);
        var path = PathUtils.PathUnder(control, Path.GetFileName(workspace) + ".jsonl");
        var journal = new LocalEvidenceLifecycle(path, openStream(path));
        try
        {
            journal.Append(new { phase = "started", workspace, operation, pid = Environment.ProcessId, at = DateTimeOffset.UtcNow });
            return journal;
        }
        catch
        {
            journal.Dispose();
            throw;
        }
    }

    /// <summary>Persists a transition. Diagnostic I/O failures cannot mask a producer error or reverse a publication.</summary>
    /// <param name="phase">Fixed lifecycle stage, with no command lines or exception messages.</param>
    /// <param name="cleanupUnconfirmed">Whether host or child settlement remains unconfirmed at this stage.</param>
    /// <param name="archiveDigest">Verified successful archive digest when captured for reuse.</param>
    internal void Record(string phase, bool cleanupUnconfirmed = false, string? archiveDigest = null)
    {
        if (_writeFailed) return;
        try
        {
            Append(new { phase, cleanupUnconfirmed, archiveDigest, at = DateTimeOffset.UtcNow });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _writeFailed = true;
            RepositoryEvidenceOutputMessages.ReportFileFailure($"Could not update local evidence journal at {_path}: {error.Message}");
        }
    }

    private void Append(object entry)
    {
        _stream.Write(JsonSerializer.SerializeToUtf8Bytes(entry));
        _stream.WriteByte((byte)'\n');
        if (_stream is FileStream fileStream)
            fileStream.Flush(flushToDisk: true);
        else
            _stream.Flush();
    }

    private static Stream OpenJournal(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read | FileShare.Delete };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    /// <summary>Marks completed disposal. Call only after the workspace lease successfully removed its own tree.</summary>
    internal void MarkRemoved() => _removed = true;

    /// <summary>Retires one journal or cleanup marker while the original file is still open.</summary>
    /// <param name="path">Absolute per-worktree control file path under a plain directory.</param>
    /// <param name="original">The invocation's writable file. On Windows it must allow delete sharing.</param>
    /// <param name="afterUnixVerification">Optional per-call race observation at the verified inactive path, before truncation.</param>
    /// <param name="afterUnixMove">Optional per-call observation of the inactive path before checking which file moved.</param>
    /// <remarks>Call under the worktree lock after any marker content checks. Windows deletes by handle.
    /// Unix has no conditional unlink by file identity, so move to a fresh private name, check the move
    /// and empty only the retained file. Never unlink or reuse the inactive name, even after verification.</remarks>
    /// <exception cref="IOException">The control entry is missing, unsafe or no longer belongs to this run.</exception>
    internal static void RetireControlFile(string path, FileStream original, Action<string>? afterUnixVerification = null,
        Action<string>? afterUnixMove = null)
    {
        var control = Path.GetDirectoryName(path)!;
        using var parent = CoverageRunOutputLease.AcquireArtifactDirectory(control,
            createMissing: false, requirePrivate: false)
            ?? throw new IOException("The local evidence control directory disappeared.");
        var name = Path.GetFileName(path);
        var identity = CoverageRunOutputLease.GetArtifactObjectIdentity(original.SafeFileHandle);
        if (OperatingSystem.IsWindows())
        {
            parent.DeleteArtifactEntry(name, maximumEntries: 1, expectedIdentity: identity);
            return;
        }

        using var retired = parent.OpenOrCreateArtifactChildDirectory("retired", requirePrivate: true);
        var inactiveName = Guid.NewGuid().ToString("N");
        var inactivePath = PathUtils.PathUnder(control, "retired", inactiveName);
        try
        {
            parent.MoveArtifactEntry(name, retired, inactiveName, replaceFile: false, expectedSourceIdentity: identity);
            afterUnixMove?.Invoke(inactivePath);
            using var moved = retired.OpenArtifactFile(inactiveName, createNew: false, requirePrivate: false);
            if (CoverageRunOutputLease.GetArtifactObjectIdentity(moved.SafeFileHandle) != identity)
                throw new IOException("The control file changed during retirement.");

            afterUnixVerification?.Invoke(inactivePath);
            original.SetLength(0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Could not retire {path}. Inspect both that path and {inactivePath}. {error.Message}", error);
        }
    }

    /// <summary>Closes the journal and retires only the current record following confirmed workspace disposal.</summary>
    public void Dispose()
    {
        try
        {
            try
            {
                if (_removed && _stream is FileStream { CanWrite: true } file)
                    RetireControlFile(_path, file);
            }
            finally { _stream.Dispose(); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RepositoryEvidenceOutputMessages.ReportFileFailure($"Inspect local evidence journal at {_path}: {error.Message}");
        }
    }

    /// <summary>Reports retained workspace paths and logical sizes, including workspaces from before journaling.</summary>
    /// <param name="scratch">The checked managed scratch parent, before creating a new workspace.</param>
    /// <param name="current">The owned workspace to exclude during the admission rescan, if any.</param>
    /// <param name="maximumEntries">Shared limit across retained roots, directories and files. Defaults to 100,000.</param>
    /// <returns>Total logical bytes, or null when the bounded inventory could not be completed.</returns>
    /// <remarks>Never follows links or reads prior proof contents. The warm restore cache is outside the inventory.</remarks>
    internal static long? Inspect(string scratch, EvidenceWorkspace? current = null, int maximumEntries = 100_000)
    {
        const string prefix = "evidence-workspace-";
        try
        {
            RepositoryEvidenceOutputLayout.RequirePlainPath(scratch);
            // GetPath validates the retained workspace identity and ownership marker.
            if (current is not null) _ = current.GetPath("run");
            long total = 0;
            var remaining = maximumEntries;
            var candidates = new DirectoryInfo(scratch).EnumerateFileSystemInfos(prefix + "*")
                .Where(entry => entry.Name.Length == prefix.Length + 32
                    && Guid.TryParseExact(entry.Name.AsSpan(prefix.Length), "N", out _));
            foreach (var entry in candidates)
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry is not DirectoryInfo directory)
                    throw new IOException("Retained evidence workspace is a link or is not a directory.");
                if (current is not null && string.Equals(directory.FullName, current.RootPath,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    _ = current.GetPath("run");
                    continue;
                }
                RepositoryEvidenceOutputLayout.RequirePlainPath(directory.FullName);
                var bytes = Measure(directory, ref remaining);
                total = checked(total + bytes);
                RepositoryEvidenceOutputMessages.AnnounceBestEffort(
                    $"Retained local evidence ({bytes} logical bytes): {directory.FullName}");
            }
            if (current is not null) _ = current.GetPath("run");
            return total;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OverflowException)
        {
            RepositoryEvidenceOutputMessages.ReportFileFailure($"Cannot inventory retained local evidence at {scratch}: {error.Message}");
            return null;
        }
    }

    /// <summary>Measures a verified directory tree without following links or silently truncating an incomplete scan.</summary>
    /// <param name="root">Plain directory whose ancestors have already been checked by the caller.</param>
    /// <param name="remaining">Shared entry budget across roots, including directories.</param>
    /// <param name="token">Cancellation for the optional pre-admission survey.</param>
    /// <param name="length">Logical bytes to count per file, defaulting to its full length.</param>
    /// <param name="depth">Root-relative directory depth, capped at 64.</param>
    /// <returns>Checked sum of logical bytes. Incomplete or unsafe scans throw.</returns>
    internal static long Measure(DirectoryInfo root, ref int remaining, CancellationToken token = default,
        Func<FileInfo, long>? length = null, int depth = 0)
    {
        if (--remaining < 0 || depth > 64)
            throw new IOException("Local evidence inventory limit exceeded.");
        long bytes = 0;
        foreach (var entry in root.EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Local evidence inventory contains a link or reparse point.");
            if (entry is DirectoryInfo directory)
                bytes = checked(bytes + Measure(directory, ref remaining, token, length, depth + 1));
            else
            {
                if (--remaining < 0)
                    throw new IOException("Local evidence inventory limit exceeded.");
                var file = (FileInfo)entry;
                bytes = checked(bytes + (length?.Invoke(file) ?? file.Length));
            }
        }
        return bytes;
    }
}
