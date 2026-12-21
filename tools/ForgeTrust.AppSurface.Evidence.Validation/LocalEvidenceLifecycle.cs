using System.Text.Json;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Reports older managed workspaces and records one managed invocation under the worktree lock.</summary>
/// <remarks>
/// Only the current lease may dispose its workspace. Records are diagnostic data, never proof of settlement
/// or permission to delete a directory. A crash can leave an incomplete last line or an orphaned record.
/// </remarks>
internal sealed class LocalEvidenceLifecycle : IDisposable
{
    private readonly string _path;
    private readonly FileStream _stream;
    private bool _writeFailed;
    private bool _removed;

    private LocalEvidenceLifecycle(string path)
    {
        _path = path;
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        _stream = new FileStream(path, options);
    }

    /// <summary>Creates a fresh journal before the validator starts a command. Never opens an earlier journal for writing.</summary>
    /// <param name="control">The checked per-worktree Git control directory.</param>
    /// <param name="workspace">The newly allocated workspace directory.</param>
    /// <param name="operation">The local execution or planning operation.</param>
    internal static LocalEvidenceLifecycle Start(string control, string workspace, string operation)
    {
        var path = PathUtils.PathUnder(control, Path.GetFileName(workspace) + ".jsonl");
        var journal = new LocalEvidenceLifecycle(path);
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
        _stream.Flush(flushToDisk: true);
    }

    /// <summary>Marks completed disposal. Call only after the workspace lease successfully removed its own tree.</summary>
    internal void MarkRemoved() => _removed = true;

    /// <summary>Closes the journal and retires only the current record following confirmed workspace disposal.</summary>
    public void Dispose()
    {
        try
        {
            _stream.Dispose();
            if (_removed) File.Delete(_path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RepositoryEvidenceOutputMessages.ReportFileFailure($"Inspect local evidence journal at {_path}: {error.Message}");
        }
    }

    /// <summary>Reports retained workspace paths and logical sizes, including workspaces from before journaling.</summary>
    /// <param name="scratch">The checked managed scratch parent, before creating a new workspace.</param>
    /// <returns>Total logical bytes, or null when the bounded inventory could not be completed.</returns>
    /// <remarks>Never follows links or reads prior proof contents. The warm restore cache is outside the inventory.</remarks>
    internal static long? Inspect(string scratch)
    {
        const string prefix = "evidence-workspace-";
        try
        {
            RepositoryEvidenceOutputLayout.RequirePlainPath(scratch);
            long total = 0;
            var remaining = 100_000;
            foreach (var directory in new DirectoryInfo(scratch).EnumerateDirectories(prefix + "*"))
            {
                if (!Guid.TryParseExact(directory.Name[prefix.Length..], "N", out _)) continue;
                RepositoryEvidenceOutputLayout.RequirePlainPath(directory.FullName);
                var bytes = Measure(directory, ref remaining);
                total = checked(total + bytes);
                RepositoryEvidenceOutputMessages.AnnounceBestEffort(
                    $"Retained local evidence ({bytes} logical bytes): {directory.FullName}");
            }
            return total;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OverflowException)
        {
            RepositoryEvidenceOutputMessages.ReportFileFailure($"Cannot inventory retained local evidence at {scratch}: {error.Message}");
            return null;
        }
    }

    private static long Measure(DirectoryInfo root, ref int remaining, int depth = 0)
    {
        if (--remaining < 0 || depth > 64)
            throw new IOException("Retained evidence inventory limit exceeded.");
        long bytes = 0;
        foreach (var entry in root.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Retained evidence contains a link or reparse point.");
            if (entry is DirectoryInfo directory)
                bytes = checked(bytes + Measure(directory, ref remaining, depth + 1));
            else
            {
                if (--remaining < 0)
                    throw new IOException("Retained evidence inventory limit exceeded.");
                bytes = checked(bytes + ((FileInfo)entry).Length);
            }
        }
        return bytes;
    }
}
