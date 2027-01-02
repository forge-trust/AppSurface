using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Core;
using static ForgeTrust.AppSurface.Evidence.Validation.RepositoryGitReader;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>A pinned regular-file blob identity and its Git executable mode.</summary>
internal sealed record RepositoryTreeBlob(string ObjectId, bool IsExecutable);

/// <summary>Associates a pinned path-policy commit with the file inventory read from its tree.</summary>
/// <param name="Commit">The full Git commit ID used to read the inventory.</param>
/// <param name="Files">Blob IDs and executable modes indexed by normalized repository-relative path.</param>
internal sealed record RepositoryTreeSnapshot(string Commit, IReadOnlyDictionary<string, RepositoryTreeBlob> Files);

/// <summary>Reads, compares and materializes pinned Git trees for the path-policy verifier.</summary>
/// <remarks>Read raw blobs without checkout transformations. Both single reads and verified batches
/// use the same object IDs, path validation and strict text decoding.</remarks>
internal static class PathPolicyGit
{
    private const long MaximumPathPolicyMaterializedBytes = 512L * 1024 * 1024;
    private const int MaximumCatFileHeaderBytes = 256;

    /// <summary>Reads the pinned tree's normalized file inventory without consulting the checkout.</summary>
    /// <param name="repository">The Git repository from which to read the tree.</param>
    /// <param name="commit">The full commit ID to read.</param>
    /// <param name="ct">Cancels the Git tree read.</param>
    /// <returns>The pinned commit and the regular files in its tree.</returns>
    internal static async Task<RepositoryTreeSnapshot> ReadTreeAsync(string repository, string commit, CancellationToken ct)
    {
        var pinnedCommit = RequireObjectId(commit);
        var entries = ParseFields(await GitBytes(repository, ct, "--no-replace-objects", "ls-tree", "-r", "-z", "--full-tree", pinnedCommit));
        var result = new Dictionary<string, RepositoryTreeBlob>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0) throw new FormatException("Git tree entry is missing its path.");
            var header = entry[..tab].Split(' ');
            var path = ValidatePath(entry[(tab + 1)..]);
            if (header.Length != 3 || header[0] is not ("100644" or "100755") || header[1] != "blob")
                throw new InvalidOperationException($"Path policy cannot materialize non-regular tree input '{path}'.");
            var blob = RequireObjectId(header[2]);
            if (blob.Length != pinnedCommit.Length) throw new FormatException("Git tree blob identity uses a different object format from its commit.");
            result.Add(path, new(blob, header[0] == "100755"));
        }
        return new(pinnedCommit, result);
    }

    /// <summary>Reads a committed blob exactly as a materialized snapshot contains it.</summary>
    internal static Task<byte[]> ReadBlobBytesAsync(string repository, string commit, string path, CancellationToken ct) =>
        GitBytes(repository, ct, "--no-replace-objects", "cat-file", "blob", RequireObjectId(commit) + ":" + ValidatePath(path));

    /// <summary>Reads a committed text blob as UTF-8 or a BOM-marked Unicode encoding.</summary>
    internal static async Task<string> ReadBlobAsync(string repository, string commit, string path, CancellationToken ct) =>
        DecodeBlob(await ReadBlobBytesAsync(repository, commit, path, ct));

    /// <summary>Decodes committed bytes with the same strict encoding checks for batch and individual reads.</summary>
    internal static string DecodeBlob(byte[] bytes)
    {
        var (encoding, offset) = bytes switch
        {
            [0xff, 0xfe, 0, 0, ..] => (new UTF32Encoding(false, true, true), 4),
            [0, 0, 0xfe, 0xff, ..] => (new UTF32Encoding(true, true, true), 4),
            [0xff, 0xfe, ..] => ((Encoding)new UnicodeEncoding(false, true, true), 2),
            [0xfe, 0xff, ..] => (new UnicodeEncoding(true, true, true), 2),
            [0xef, 0xbb, 0xbf, ..] => (StrictUtf8, 3),
            _ => (StrictUtf8, 0)
        };
        return encoding.GetString(bytes, offset, bytes.Length - offset);
    }

    /// <summary>Reads a bounded unified diff between two caller-owned, normalized text files.</summary>
    /// <remarks>Git's no-index comparison reports exit code 1 for a difference.</remarks>
    internal static async Task<string> DiffLinesAsync(string scratch, string before, string after, CancellationToken ct)
    {
        var bytes = await RunGitAsync(scratch,
            ["--no-replace-objects", "diff", "--no-index", "--text", "--no-ext-diff", "--no-textconv",
                "--no-color", "--diff-algorithm=myers", "--unified=0", "--", before, after],
            ct, CaptureGitOutputAsync, exitOneIsSuccess: true);
        return StrictUtf8.GetString(bytes);
    }

    /// <summary>Materializes raw blobs from a committed tree into an empty path-policy workspace.</summary>
    /// <param name="repository">The Git repository that owns the snapshot's objects.</param>
    /// <param name="snapshot">The pinned commit and file inventory to materialize.</param>
    /// <param name="destination">The fresh or empty directory that will receive the files.</param>
    /// <param name="scratch">The existing directory in which to stage the materialized tree.</param>
    /// <param name="ct">Cancels materialization and cleans up the staging directory.</param>
    /// <remarks>Git's batch object stream bypasses archive attributes and checkout conversions.</remarks>
    internal static async Task MaterializeTreeAsync(string repository, RepositoryTreeSnapshot snapshot,
        string destination, string scratch, CancellationToken ct)
    {
        var root = Path.GetFullPath(repository);
        var pinnedCommit = RequireObjectId(snapshot.Commit);
        var blobs = new List<Blob>(snapshot.Files.Count);
        foreach (var (path, treeBlob) in snapshot.Files)
        {
            ValidatePath(path);
            var objectId = RequireObjectId(treeBlob.ObjectId);
            if (objectId.Length != pinnedCommit.Length)
                throw new FormatException("Git tree blob identity uses a different object format from its commit.");
            blobs.Add(new(path, objectId, treeBlob.IsExecutable));
        }
        var requestBytes = blobs.Sum(blob => (long)blob.ObjectId.Length + 1);
        if (requestBytes > MaximumOutputBytes)
            throw new InvalidOperationException("Path policy Git object request exceeded its size limit.");

        var scratchRoot = Path.GetFullPath(scratch);
        if (!Directory.Exists(scratchRoot)) throw new DirectoryNotFoundException("Path policy scratch directory does not exist.");
        var staging = PathUtils.PathUnder(scratchRoot, ".path-policy-" + Guid.NewGuid().ToString("N"));
        var target = Path.GetFullPath(destination);
        if (File.Exists(target)) throw new IOException("Path policy destination is a file.");
        if (Directory.Exists(target) && new DirectoryInfo(target).LinkTarget is not null)
            throw new IOException("Path policy destination cannot be a symbolic link.");
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            throw new IOException("Path policy destination must be empty.");

        Directory.CreateDirectory(staging);
        try
        {
            if (blobs.Count > 0) await MaterializePathPolicyBlobsAsync(root, blobs, staging, ct);
            ct.ThrowIfCancellationRequested();

            if (Directory.Exists(target)) Directory.Delete(target);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>A committed blob identity and destination details expected in a Git batch response.</summary>
    /// <param name="Path">The normalized path where the blob will be materialized.</param>
    /// <param name="ObjectId">The expected Git object identifier.</param>
    /// <param name="IsExecutable">Whether the materialized file should receive executable permissions.</param>
    internal readonly record struct Blob(string Path, string ObjectId, bool IsExecutable);

    /// <summary>Reads distinct pinned blobs for one comparison in a single verified Git batch.</summary>
    /// <param name="repository">Checkout containing both pinned trees.</param>
    /// <param name="objectIds">Full blob identities from the tree inventories, in request order.</param>
    /// <param name="ct">Cancels the entire batch, including pipe cleanup.</param>
    /// <param name="combinedLimit">Maximum retained bytes, normally 16 MiB. Tests may lower the limit.</param>
    /// <returns>Bytes keyed by lowercase identity, or an empty map when individual reads are required.</returns>
    /// <remarks>Only aggregate size triggers fallback. Malformed responses and Git failures abort the scan.</remarks>
    internal static async Task<IReadOnlyDictionary<string, byte[]>> ReadInputBatchAsync(
        string repository, IEnumerable<string> objectIds, CancellationToken ct, int combinedLimit = MaximumOutputBytes)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(combinedLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(combinedLimit, MaximumOutputBytes);
        var blobs = objectIds.Select(RequireObjectId).Distinct(StringComparer.Ordinal)
            .Select(id => new Blob(id, id, false)).ToArray();
        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (blobs.Length == 0 || blobs.Sum(blob => (long)blob.ObjectId.Length + 1) > MaximumOutputBytes)
            return contents;

        var remaining = combinedLimit;
        try
        {
            await RunPathPolicyBatchAsync(repository, blobs,
                (stream, token) => ReadCatFileObjectsAsync(stream, blobs, OpenBuffer, null, token), ct);
        }
        catch (BatchBudgetExceededException)
        {
            contents.Clear();
        }
        return contents;

        Stream OpenBuffer(Blob blob, long length)
        {
            if (length > remaining) throw new BatchBudgetExceededException();
            var bytes = new byte[(int)length];
            remaining -= bytes.Length;
            contents.Add(blob.ObjectId, bytes);
            return new MemoryStream(bytes, writable: true);
        }
    }

    private sealed class BatchBudgetExceededException : Exception;

    private static Task MaterializePathPolicyBlobsAsync(string repository, IReadOnlyList<Blob> blobs,
        string staging, CancellationToken ct) =>
        RunPathPolicyBatchAsync(repository, blobs, (stream, token) => ReadCatFileObjectsAsync(stream, blobs, staging, token), ct);

    private static Task RunPathPolicyBatchAsync(string repository, IReadOnlyList<Blob> blobs,
        Func<Stream, CancellationToken, Task> readObjects, CancellationToken ct) =>
        RunGitAsync(repository, ["--no-replace-objects", "cat-file", "--batch"], ct,
            (stream, command, captureToken) => CaptureBatchOutputAsync(stream, readObjects, command, captureToken),
            (process, cancellationToken) => WriteCatFileRequestsAsync(process, blobs, cancellationToken));

    private static async Task<GitOutput> CaptureBatchOutputAsync(Stream stream, Func<Stream, CancellationToken, Task> readObjects,
        CancellationTokenSource command, CancellationToken captureToken)
    {
        using var buffered = new BufferedStream(stream, 32768);
        ExceptionDispatchInfo? parseFailure = null;
        try
        {
            await readObjects(buffered, command.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            parseFailure = ExceptionDispatchInfo.Capture(exception);
            command.Cancel();
        }

        // Parsing may stop before the pipe closes. Observe EOF so shutdown can confirm capture.
        await buffered.CopyToAsync(Stream.Null, captureToken);
        return new GitOutput([], parseFailure);
    }

    private static async Task WriteCatFileRequestsAsync(Process process, IReadOnlyList<Blob> blobs,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(66);
        try
        {
            foreach (var blob in blobs)
            {
                var length = Encoding.ASCII.GetBytes(blob.ObjectId.AsSpan(), buffer);
                buffer[length] = (byte)'\n';
                await process.StandardInput.BaseStream.WriteAsync(buffer.AsMemory(0, length + 1), cancellationToken);
            }
            await process.StandardInput.BaseStream.FlushAsync(cancellationToken);
        }
        finally
        {
            try { process.StandardInput.Close(); }
            catch (IOException)
            {
                // Git may already have closed the pipe. Preserve the write or flush outcome.
            }
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Validates and writes raw Git batch-object responses for the requested blobs.</summary>
    /// <param name="output">The caller-owned cat-file batch response stream.</param>
    /// <param name="blobs">The ordered blob identities and destination details expected in the response.</param>
    /// <param name="staging">The empty workspace root that receives validated blob bytes.</param>
    /// <param name="cancellationToken">Cancels reads and writes for this batch.</param>
    /// <returns>A task that completes after every response has been validated and written.</returns>
    /// <remarks>
    /// The response is bounded. Headers and terminators are checked, and each blob hash is verified before success.
    /// </remarks>
    internal static Task ReadCatFileObjectsAsync(Stream output, IReadOnlyList<Blob> blobs,
        string staging, CancellationToken cancellationToken)
    {
        return ReadCatFileObjectsAsync(output, blobs, OpenFile, SetPermissions, cancellationToken);

        Stream OpenFile(Blob blob, long length)
        {
            var fullPath = PathUtils.PathUnder(staging, blob.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            return new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                32768, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }

        void SetPermissions(Blob blob)
        {
            if (!blob.IsExecutable || OperatingSystem.IsWindows()) return;
            var fullPath = PathUtils.PathUnder(staging, blob.Path);
            var mode = File.GetUnixFileMode(fullPath);
            File.SetUnixFileMode(fullPath, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
    }

    private static async Task ReadCatFileObjectsAsync(Stream output, IReadOnlyList<Blob> blobs,
        Func<Blob, long, Stream> open, Action<Blob>? verified, CancellationToken cancellationToken)
    {
        var header = new char[MaximumCatFileHeaderBytes];
        var singleByte = new byte[1];
        var buffer = ArrayPool<byte>.Shared.Rent(32768);
        long totalOutputBytes = 0;
        try
        {
            foreach (var blob in blobs)
            {
                var headerLength = await ReadCatFileHeaderAsync(output, header, singleByte, cancellationToken);
                var fields = new string(header, 0, headerLength).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 3 || !fields[0].Equals(blob.ObjectId, StringComparison.OrdinalIgnoreCase) || fields[1] != "blob" ||
                    !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var blobLength))
                    throw new InvalidDataException($"Git returned an invalid object header for '{blob.Path}'.");

                var recordOverhead = (long)headerLength + 2;
                if (blobLength > MaximumPathPolicyMaterializedBytes - totalOutputBytes - recordOverhead)
                    throw new InvalidOperationException("Path policy Git object output exceeded its size limit.");
                totalOutputBytes += recordOverhead + blobLength;

                using var hash = IncrementalHash.CreateHash(blob.ObjectId.Length == 40 ? HashAlgorithmName.SHA1 : HashAlgorithmName.SHA256);
                hash.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"blob {blobLength}\0")));
                await using (var destination = open(blob, blobLength))
                {
                    var remaining = blobLength;
                    while (remaining > 0)
                    {
                        var wanted = (int)Math.Min(buffer.Length, remaining);
                        var read = await output.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken);
                        if (read == 0) throw new EndOfStreamException($"Git object data ended early for '{blob.Path}'.");
                        hash.AppendData(buffer.AsSpan(0, read));
                        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        remaining -= read;
                    }
                    await destination.FlushAsync(cancellationToken);
                }

                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(blob.ObjectId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Git object bytes do not match the pinned blob identity for '{blob.Path}'.");
                if (await output.ReadAsync(singleByte, cancellationToken) != 1 || singleByte[0] != (byte)'\n')
                    throw new InvalidDataException($"Git object response is truncated after '{blob.Path}'.");

                verified?.Invoke(blob);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static async Task<int> ReadCatFileHeaderAsync(Stream stream, char[] header, byte[] singleByte, CancellationToken ct)
    {
        var length = 0;
        while (length < header.Length)
        {
            var read = await stream.ReadAsync(singleByte, ct);
            if (read == 0) throw new EndOfStreamException("Git object response ended before its header.");
            if (singleByte[0] == (byte)'\n') return length;
            if (singleByte[0] is < 0x20 or > 0x7e) throw new InvalidDataException("Git object response header is not printable ASCII.");
            header[length++] = (char)singleByte[0];
        }
        throw new InvalidDataException("Git object response header exceeded its size limit.");
    }
}
