using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>A pinned repository snapshot and its canonical changed-path inventory.</summary>
internal sealed record RepositoryChangeSet(string HeadCommit, string BaseCommit, IReadOnlyList<NormalizedDiffPath> Paths, string SourceDigest);
/// <summary>A pinned regular-file blob identity and its Git executable mode.</summary>
internal sealed record RepositoryTreeBlob(string ObjectId, bool IsExecutable);

/// <summary>Collects a deterministic, bounded Git change inventory for local development and workflow events.</summary>
internal sealed class RepositoryGitChanges
{
    private const int MaximumOutputBytes = 16 * 1024 * 1024;
    private const int MaximumErrorBytes = 64 * 1024;
    private const long MaximumPathPolicyMaterializedBytes = 512L * 1024 * 1024;
    private const int MaximumCatFileHeaderBytes = 256;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// Binds committed, staged, unstaged and nonignored untracked changes to a local source digest.
    /// Git observes executable bits on Unix and uses its configured file-mode behavior on Windows.
    /// </summary>
    internal async Task<RepositoryChangeSet> CollectLocalAsync(string repository, string baseRevision, CancellationToken ct)
    {
        ValidateBaseRevision(baseRevision);
        var root = Path.GetFullPath(repository);
        // These flags can make diff/status omit tracked bytes that a local build still reads.
        var indexEntries = ParseFields(await GitBytes(root, ct, "ls-files", "-v", "-z"));
        if (indexEntries.Any(entry => entry.Length > 0 && (char.IsAsciiLetterLower(entry[0]) || entry[0] == 'S')))
            throw new InvalidOperationException("Local evidence cannot bind tracked source with assume-unchanged or skip-worktree flags. Clear those flags explicitly before collecting evidence.");
        var head = await GitText(root, ct, "rev-parse", "--verify", "HEAD^{commit}");
        var baseSha = await GitText(root, ct, "rev-parse", "--verify", baseRevision + "^{commit}");
        var merge = await GitText(root, ct, "merge-base", baseSha, head);
        var paths = new List<NormalizedDiffPath>();
        paths.AddRange(ParseNameStatus(await GitBytes(root, ct, "diff", "--no-ext-diff", "--no-textconv", "--name-status", "-z", "--find-renames", "--find-copies", "--find-copies-harder", merge, head, "--")));
        paths.AddRange(ParseNameStatus(await GitBytes(root, ct, "diff", "--no-ext-diff", "--no-textconv", "--name-status", "-z", "--find-renames", "--find-copies", "--find-copies-harder", "--cached", head, "--")));
        paths.AddRange(ParseNameStatus(await GitBytes(root, ct, "diff", "--no-ext-diff", "--no-textconv", "--name-status", "-z", "--find-renames", "--find-copies", "--find-copies-harder", "--")));
        var untracked = await GitBytes(root, ct, "ls-files", "--others", "--exclude-standard", "-z");
        foreach (var path in ParsePathList(untracked)) paths.Add(new NormalizedDiffPath(path, "added"));
        var normalized = Canonicalize(paths);
        var digest = await ComputeLocalDigest(root, head, merge, normalized, ct);
        return new(head, merge, normalized, digest);
    }

    /// <summary>Resolves a workflow event's committed range and verifies that its head matches the checkout.</summary>
    /// <param name="repository">Git checkout with the history needed by the event.</param>
    /// <param name="eventFile">GitHub event payload file.</param>
    /// <param name="eventName">One of pull_request, push, or workflow_dispatch.</param>
    /// <param name="workflowSha">GitHub workflow commit used when the event omits a usable commit.</param>
    /// <param name="ct">Cancels payload reads and Git operations.</param>
    /// <returns>The verified range, normalized files, and inventory digest.</returns>
    /// <exception cref="InvalidOperationException">Git cannot verify the range, or the event's head differs from the checkout.</exception>
    internal async Task<RepositoryChangeSet> CollectEventAsync(string repository, string eventFile, string eventName,
        string? workflowSha, CancellationToken ct)
    {
        var root = Path.GetFullPath(repository);
        using var doc = ValidationProof.ReadJsonFile(eventFile, MaximumOutputBytes, ct);
        var data = doc.RootElement;
        string head, @base;
        IReadOnlyList<NormalizedDiffPath> paths;
        if (eventName == "pull_request")
        {
            var pr = data.GetProperty("pull_request");
            var targetBase = Commit(pr.GetProperty("base").GetProperty("sha").GetString());
            head = Commit(pr.GetProperty("head").GetProperty("sha").GetString());
            await GitText(root, ct, "cat-file", "-e", targetBase + "^{commit}");
            @base = await GitText(root, ct, "merge-base", targetBase, head);
            paths = await Diff(root, @base, head, ct);
        }
        else if (eventName == "push")
        {
            @base = Commit(data.GetProperty("before").GetString());
            head = Commit(data.TryGetProperty("after", out var after) ? after.GetString() : workflowSha);
            if (IsZero(@base))
            {
                head = ResolveFallbackHead(head, workflowSha);
                paths = await Inventory(root, head, ct);
                @base = await EmptyTree(root, ct);
            }
            else paths = await Diff(root, @base, head, ct);
        }
        else if (eventName == "workflow_dispatch")
        {
            head = Commit(workflowSha ?? data.GetProperty("after").GetString());
            @base = head;
            paths = await Inventory(root, head, ct);
        }
        else throw new InvalidOperationException("Unsupported GitHub event for repository change collection.");

        var actualHead = await GitText(root, ct, "rev-parse", "--verify", "HEAD^{commit}");
        if (!string.Equals(actualHead, head, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Checked-out HEAD does not match the workflow event head.");
        var canonical = Canonicalize(paths);
        if (canonical.Count == 0) throw new InvalidOperationException("Workflow event produced an empty changed-path inventory.");
        return new(head, @base, canonical, DigestInventory(head, @base, canonical));
    }

    /// <summary>Collects the same committed comparison used by PR path policy against a local target ref.</summary>
    internal async Task<RepositoryChangeSet> CollectCommittedPathPolicyAsync(string repository, string targetRevision, CancellationToken ct)
    {
        ValidateBaseRevision(targetRevision);
        var root = Path.GetFullPath(repository);
        var head = Commit(await GitText(root, ct, "--no-replace-objects", "rev-parse", "--verify", "HEAD^{commit}"));
        var target = Commit(await GitText(root, ct, "--no-replace-objects", "rev-parse", "--verify", "--end-of-options", targetRevision + "^{commit}"));
        return await CollectCommittedPathPolicyRangeAsync(root, target, head, ct);
    }

    /// <summary>Collects a pull-request path-policy range from its event payload and verifies the checked-out head.</summary>
    /// <param name="repository">Git checkout with the history needed by the pull request.</param>
    /// <param name="eventFile">GitHub pull-request event payload file.</param>
    /// <param name="ct">Cancels payload reads and Git operations.</param>
    /// <returns>The verified committed range, normalized files, and inventory digest.</returns>
    /// <exception cref="InvalidOperationException">Git cannot verify a unique merge base or the event head differs from the checkout.</exception>
    internal async Task<RepositoryChangeSet> CollectPullRequestPathPolicyAsync(string repository, string eventFile,
        CancellationToken ct)
    {
        var root = Path.GetFullPath(repository);
        using var doc = ValidationProof.ReadJsonFile(eventFile, MaximumOutputBytes, ct);
        var pullRequest = doc.RootElement.GetProperty("pull_request");
        var target = Commit(pullRequest.GetProperty("base").GetProperty("sha").GetString());
        var head = Commit(pullRequest.GetProperty("head").GetProperty("sha").GetString());
        var range = await CollectCommittedPathPolicyRangeAsync(root, target, head, ct);

        var actualHead = await GitText(root, ct, "--no-replace-objects", "rev-parse", "--verify", "HEAD^{commit}");
        if (!actualHead.Equals(head, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Checked-out HEAD does not match the workflow event head.");
        return range;
    }

    private static async Task<RepositoryChangeSet> CollectCommittedPathPolicyRangeAsync(string repository,
        string target, string head, CancellationToken ct)
    {
        await GitText(repository, ct, "--no-replace-objects", "cat-file", "-e", target + "^{commit}");
        var @base = await UniqueMergeBaseAsync(repository, target, head, ct);
        var paths = Canonicalize(await Diff(repository, @base, head, ct, ["--no-replace-objects"]));
        return new(head, @base, paths, DigestInventory(head, @base, paths));
    }

    private static async Task<string> UniqueMergeBaseAsync(string repository, string target, string head, CancellationToken ct)
    {
        var result = await GitText(repository, ct, "--no-replace-objects", "merge-base", "--all", target, head);
        if (result.Contains('\n')) throw new InvalidOperationException("Path policy requires exactly one merge base. Rebase the comparison or choose an unambiguous target ref.");
        return Commit(result);
    }

    /// <summary>Reads the pinned tree's normalized file inventory, blob identities and executable modes without consulting the checkout.</summary>
    internal static async Task<IReadOnlyDictionary<string, RepositoryTreeBlob>> ReadPathPolicyTreeAsync(string repository, string commit, CancellationToken ct)
    {
        var pinnedCommit = Commit(commit);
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
            var blob = Commit(header[2]);
            if (blob.Length != pinnedCommit.Length) throw new FormatException("Git tree blob identity uses a different object format from its commit.");
            result.Add(path, new(blob, header[0] == "100755"));
        }
        return result;
    }

    /// <summary>Reads one UTF-8 source blob from a committed tree.</summary>
    internal static async Task<string> ReadPathPolicyBlobAsync(string repository, string commit, string path, CancellationToken ct)
    {
        var bytes = await GitBytes(repository, ct, "--no-replace-objects", "cat-file", "blob", Commit(commit) + ":" + ValidatePath(path));
        var offset = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
        return StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
    }

    /// <summary>Materializes raw blobs from a committed tree into an empty path-policy workspace.</summary>
    /// <remarks>Git's batch object stream bypasses archive attributes and checkout conversions.</remarks>
    internal static async Task MaterializePathPolicyTreeAsync(string repository, string commit,
        IReadOnlyDictionary<string, RepositoryTreeBlob> files, string destination, string scratch, CancellationToken ct)
    {
        var root = Path.GetFullPath(repository);
        var pinnedCommit = Commit(commit);
        var blobs = new List<PathPolicyBlob>(files.Count);
        foreach (var (path, treeBlob) in files)
        {
            ValidatePath(path);
            var objectId = Commit(treeBlob.ObjectId);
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
    internal readonly record struct PathPolicyBlob(string Path, string ObjectId, bool IsExecutable);

    private static async Task MaterializePathPolicyBlobsAsync(string repository, IReadOnlyList<PathPolicyBlob> blobs,
        string staging, CancellationToken ct)
    {
        using var process = CreateGitProcess(repository, "--no-replace-objects", "cat-file", "--batch");
        ct.ThrowIfCancellationRequested();
        if (!process.Start()) throw new InvalidOperationException("Could not start Git.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var input = WriteCatFileRequestsAsync(process, blobs, timeout);
        var output = ReadCatFileObjectsAsync(process.StandardOutput.BaseStream, blobs, staging, timeout);
        var error = ReadBounded(process.StandardError.BaseStream, MaximumErrorBytes, timeout);
        var exit = process.WaitForExitAsync(timeout.Token);
        try
        {
            await Task.WhenAll(input, output, error, exit);
            if (process.ExitCode != 0) throw new InvalidOperationException("Git cat-file failed: " + StrictUtf8.GetString(error.Result));
        }
        catch (Exception failure)
        {
            var deadlineExpired = timeout.IsCancellationRequested && !ct.IsCancellationRequested;
            try { await StopGitProcessAsync(process, timeout); }
            catch (TimeoutException)
            {
                // Keep the caller's cancellation or the original Git batch failure.
            }
            ct.ThrowIfCancellationRequested();
            if (output.IsFaulted) await output;
            if (input.IsFaulted) await input;
            if (error.IsFaulted) await error;
            if (failure is OperationCanceledException && deadlineExpired)
                throw new TimeoutException("Git object materialization exceeded its 30-second deadline.", failure);
            throw;
        }
    }

    private static async Task WriteCatFileRequestsAsync(Process process, IReadOnlyList<PathPolicyBlob> blobs,
        CancellationTokenSource lifetime)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(66);
        try
        {
            foreach (var blob in blobs)
            {
                var length = Encoding.ASCII.GetBytes(blob.ObjectId.AsSpan(), buffer);
                buffer[length] = (byte)'\n';
                await process.StandardInput.BaseStream.WriteAsync(buffer.AsMemory(0, length + 1), lifetime.Token);
            }
            await process.StandardInput.BaseStream.FlushAsync(lifetime.Token);
        }
        catch
        {
            lifetime.Cancel();
            throw;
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
    /// <param name="output">The cat-file batch response stream.</param>
    /// <param name="blobs">The ordered blob identities and destination details expected in the response.</param>
    /// <param name="staging">The empty workspace root that receives validated blob bytes.</param>
    /// <param name="lifetime">The linked operation lifetime, which is canceled when parsing fails.</param>
    /// <returns>A task that completes after every response has been validated and written.</returns>
    /// <remarks>
    /// The response is bounded. Headers and terminators are checked, and each blob hash is verified before success.
    /// </remarks>
    internal static async Task ReadCatFileObjectsAsync(Stream output, IReadOnlyList<PathPolicyBlob> blobs,
        string staging, CancellationTokenSource lifetime)
    {
        using var buffered = new BufferedStream(output, 32768);
        var header = new char[MaximumCatFileHeaderBytes];
        var singleByte = new byte[1];
        var buffer = ArrayPool<byte>.Shared.Rent(32768);
        long totalOutputBytes = 0;
        try
        {
            foreach (var blob in blobs)
            {
                var headerLength = await ReadCatFileHeaderAsync(buffered, header, singleByte, lifetime.Token);
                var fields = new string(header, 0, headerLength).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 3 || !fields[0].Equals(blob.ObjectId, StringComparison.OrdinalIgnoreCase) || fields[1] != "blob" ||
                    !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var blobLength))
                    throw new InvalidDataException($"Git returned an invalid object header for '{blob.Path}'.");

                var recordOverhead = (long)headerLength + 2;
                if (blobLength > MaximumPathPolicyMaterializedBytes - totalOutputBytes - recordOverhead)
                    throw new InvalidOperationException("Path policy Git object output exceeded its size limit.");
                totalOutputBytes += recordOverhead + blobLength;

                var fullPath = PathUtils.PathUnder(staging, blob.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                using var hash = IncrementalHash.CreateHash(blob.ObjectId.Length == 40 ? HashAlgorithmName.SHA1 : HashAlgorithmName.SHA256);
                hash.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"blob {blobLength}\0")));
                await using (var destination = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    32768, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    var remaining = blobLength;
                    while (remaining > 0)
                    {
                        var wanted = (int)Math.Min(buffer.Length, remaining);
                        var read = await buffered.ReadAsync(buffer.AsMemory(0, wanted), lifetime.Token);
                        if (read == 0) throw new EndOfStreamException($"Git object data ended early for '{blob.Path}'.");
                        hash.AppendData(buffer.AsSpan(0, read));
                        await destination.WriteAsync(buffer.AsMemory(0, read), lifetime.Token);
                        remaining -= read;
                    }
                    await destination.FlushAsync(lifetime.Token);
                }

                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(blob.ObjectId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Git object bytes do not match the pinned blob identity for '{blob.Path}'.");
                if (await buffered.ReadAsync(singleByte, lifetime.Token) != 1 || singleByte[0] != (byte)'\n')
                    throw new InvalidDataException($"Git object response is truncated after '{blob.Path}'.");

                if (blob.IsExecutable && !OperatingSystem.IsWindows())
                {
                    var mode = File.GetUnixFileMode(fullPath);
                    File.SetUnixFileMode(fullPath, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                }
            }
        }
        catch
        {
            lifetime.Cancel();
            throw;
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

    internal static IReadOnlyList<NormalizedDiffPath> ParseNameStatus(ReadOnlySpan<byte> data)
    {
        var fields = ParseFields(data);
        var result = new List<NormalizedDiffPath>();
        for (var i = 0; i < fields.Count;)
        {
            var status = fields[i++];
            if (status.Length == 0 || status[0] is not ('A' or 'C' or 'D' or 'M' or 'R' or 'T' or 'U')) throw new FormatException("Malformed Git name-status record.");
            if (status[0] == 'U') throw new FormatException("Git inventory contains an unresolved merge conflict.");
            if (status.Length > 1 && (!int.TryParse(status.AsSpan(1), out var score) || score is < 0 or > 100 || status[0] is not ('R' or 'C'))) throw new FormatException("Malformed Git rename/copy score.");
            if (status.Length == 1 && status[0] is 'R' or 'C') throw new FormatException("Git rename/copy status requires a score.");
            var rename = status[0] is 'R' or 'C';
            if (i + (rename ? 2 : 1) > fields.Count) throw new FormatException("Truncated Git name-status record.");
            if (rename)
            {
                var oldPath = ValidatePath(fields[i++]); var newPath = ValidatePath(fields[i++]);
                result.Add(new(newPath, status[0] == 'C' ? "copied" : "renamed", oldPath));
            }
            else
            {
                var path = ValidatePath(fields[i++]);
                result.Add(new(path, status[0] switch { 'A' => "added", 'D' => "deleted", 'T' => "type-changed", 'U' => "unmerged", _ => "modified" }));
            }
        }
        return Canonicalize(result);
    }

    /// <summary>Writes a bounded patch with fixed a/ and b/ prefixes for local changed-line gating.</summary>
    internal async Task WriteLocalPatchAsync(string repository, string baseCommit, IReadOnlyList<NormalizedDiffPath> paths,
        string output, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(repository);
        var patch = await GitBytes(root, cancellationToken, "diff", "--no-ext-diff", "--no-textconv", "--unified=0", baseCommit, "--");
        using var bytes = new MemoryStream();
        bytes.Write(patch);
        foreach (var relative in ParsePathList(await GitBytes(root, cancellationToken, "ls-files", "--others", "--exclude-standard", "-z")))
        {
            if (!paths.Any(path => path.Path == relative)) throw new InvalidOperationException("Local source changed before patch capture.");
            var full = Path.Join(root, relative);
            if (new FileInfo(full).LinkTarget is not null) continue;
            var info = new FileInfo(full);
            if (info.Length > MaximumOutputBytes) throw new InvalidOperationException("Untracked patch input exceeds its byte limit.");
            var content = await File.ReadAllBytesAsync(full, cancellationToken);
            var header = $"diff --git a/{relative} b/{relative}\nnew file mode 100644\n--- /dev/null\n+++ b/{relative}\n";
            string addition;
            try
            {
                var text = StrictUtf8.GetString(content);
                if (text.Contains('\0')) throw new DecoderFallbackException();
                var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                var count = text.Length == 0 ? 0 : lines.Length - (text.EndsWith('\n') ? 1 : 0);
                addition = count == 0 ? header : header + $"@@ -0,0 +1,{count} @@\n" + string.Concat(lines.Take(count).Select(line => "+" + line + "\n"));
            }
            catch (DecoderFallbackException) { addition = header + "Binary files /dev/null and b/" + relative + " differ\n"; }
            bytes.Write(Encoding.UTF8.GetBytes(addition));
            if (bytes.Length > MaximumOutputBytes) throw new InvalidOperationException("Local patch exceeds its byte limit.");
        }
        await File.WriteAllBytesAsync(output, bytes.ToArray(), cancellationToken);
    }

    /// <summary>Reads a bounded scalar identity from Git without a shell.</summary>
    internal static Task<string> ReadIdentityAsync(string repository, CancellationToken cancellationToken, params string[] arguments) =>
        GitText(Path.GetFullPath(repository), cancellationToken, arguments);

    private static async Task<IReadOnlyList<NormalizedDiffPath>> Diff(string root, string @base, string head, CancellationToken ct,
        string[]? gitOptions = null)
    {
        gitOptions ??= [];
        var actual = await GitText(root, ct, [.. gitOptions, "rev-parse", "--verify", head + "^{commit}"]);
        if (!actual.Equals(head, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Event head cannot be resolved to the requested commit.");
        await GitText(root, ct, [.. gitOptions, "cat-file", "-e", @base + "^{commit}"]);
        return ParseNameStatus(await GitBytes(root, ct, [.. gitOptions, "diff", "--no-ext-diff", "--no-textconv", "--name-status", "-z", "--find-renames", "--find-copies", "--find-copies-harder", @base, head, "--"]));
    }

    private static async Task<IReadOnlyList<NormalizedDiffPath>> Inventory(string root, string head, CancellationToken ct)
    {
        await GitText(root, ct, "cat-file", "-e", head + "^{commit}");
        return ParsePathList(await GitBytes(root, ct, "ls-tree", "-r", "--name-only", "-z", head)).Select(path => new NormalizedDiffPath(path, "added")).ToArray();
    }

    private static async Task<string> ComputeLocalDigest(string root, string head, string @base, IReadOnlyList<NormalizedDiffPath> paths, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(hash, head);
        Add(hash, @base);
        // Include the complete staged and unstaged patch bytes so mode-only and index-only
        // state changes remain visible even when the checked-out file content is identical.
        Add(hash, EvidenceDigest.Sha256(await GitBytes(root, ct, "diff", "--binary", "--full-index", "--no-ext-diff", "--no-textconv", "--cached", head, "--")));
        Add(hash, EvidenceDigest.Sha256(await GitBytes(root, ct, "diff", "--binary", "--full-index", "--no-ext-diff", "--no-textconv", "--")));
        Add(hash, EvidenceDigest.Sha256(await GitBytes(root, ct, "ls-files", "--others", "--exclude-standard", "-z")));
        foreach (var p in paths)
        {
            Add(hash, p.Kind);
            Add(hash, p.Path);
            Add(hash, p.PreviousPath ?? string.Empty);
            foreach (var path in p.PreviousPath is null ? new[] { p.Path } : new[] { p.PreviousPath, p.Path })
            {
                var full = Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
                if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) { Add(hash, "outside-root"); continue; }
                var cursor = root;
                var symlink = false;
                foreach (var component in path.Split('/'))
                {
                    cursor = Path.Combine(cursor, component);
                    var linkTarget = new FileInfo(cursor).LinkTarget;
                    if (linkTarget is not null)
                    {
                        Add(hash, "symlink");
                        Add(hash, linkTarget);
                        symlink = true;
                        break;
                    }
                    if (!File.Exists(cursor) && !Directory.Exists(cursor))
                    {
                        Add(hash, "missing");
                        symlink = true;
                        break;
                    }
                }
                if (symlink) continue;
                Add(hash, Convert.ToHexString(await HashFile(full, ct)));
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static async Task<byte[]> HashFile(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await SHA256.HashDataAsync(stream, ct);
    }

    private static string DigestInventory(string head, string @base, IReadOnlyList<NormalizedDiffPath> paths)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(hash, head);
        Add(hash, @base);
        foreach (var path in paths)
        {
            Add(hash, path.Kind);
            Add(hash, path.Path);
            Add(hash, path.PreviousPath ?? string.Empty);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void Add(IncrementalHash hash, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        Span<byte> length = stackalloc byte[sizeof(int)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    private static IReadOnlyList<NormalizedDiffPath> Canonicalize(IEnumerable<NormalizedDiffPath> paths) => paths
        .Distinct()
        .OrderBy(path => path.Path, StringComparer.Ordinal)
        .ThenBy(path => path.PreviousPath, StringComparer.Ordinal)
        .ThenBy(path => path.Kind, StringComparer.Ordinal)
        .ToArray();

    private static string Commit(string? value) => value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit)
        ? value.ToLowerInvariant()
        : throw new FormatException("Event commit SHA must contain exactly 40 or 64 hexadecimal characters.");
    private static bool IsZero(string sha) => sha.All(c => c == '0');
    private static string ResolveFallbackHead(string head, string? workflowSha) => IsZero(head) ? Commit(workflowSha) : head;
    private static void ValidateBaseRevision(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith("-", StringComparison.Ordinal) || value.Any(char.IsControl))
            throw new ArgumentException("Base revision is invalid.", nameof(value));
    }
    private static Task<string> EmptyTree(string root, CancellationToken ct) => GitText(root, ct, "hash-object", "-t", "tree", "--stdin");
    private static string ValidatePath(string path)
    {
        if (path.Length == 0 || path[0] == '/' || path.Contains('\\') || path.Trim() != path || path.Any(char.IsControl) || path.Split('/').Any(s => s is "" or "." or "..")) throw new FormatException("Git path is not a safe normalized repository-relative path.");
        return path;
    }
    private static List<string> ParseFields(ReadOnlySpan<byte> data)
    {
        var fields = new List<string>();
        var start = 0;
        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] != 0) continue;
            try { fields.Add(StrictUtf8.GetString(data[start..i])); }
            catch (DecoderFallbackException exception) { throw new FormatException("Git path is not valid UTF-8.", exception); }
            start = i + 1;
        }
        if (start != data.Length) throw new FormatException("Git NUL-delimited output is truncated.");
        return fields;
    }
    private static List<string> ParsePathList(ReadOnlySpan<byte> data) => ParseFields(data).Select(ValidatePath).ToList();
    private static async Task<string> GitText(string root, CancellationToken ct, params string[] args) => StrictUtf8.GetString(await GitBytes(root, ct, args)).Trim();
    private static async Task<byte[]> GitBytes(string root, CancellationToken ct, params string[] args)
    {
        ct.ThrowIfCancellationRequested();
        using var process = CreateGitProcess(root, args);
        if (!process.Start()) throw new InvalidOperationException("Could not start Git.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var output = ReadBounded(process.StandardOutput.BaseStream, MaximumOutputBytes, timeout);
        var error = ReadBounded(process.StandardError.BaseStream, MaximumErrorBytes, timeout);
        process.StandardInput.Close();
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            var bytes = await output;
            var stderr = await error;
            if (process.ExitCode != 0) throw new InvalidOperationException("Git command failed: " + StrictUtf8.GetString(stderr));
            return bytes;
        }
        catch (Exception failure)
        {
            var deadlineExpired = timeout.IsCancellationRequested;
            await StopGitProcessAsync(process, timeout);
            // Observe both readers even if one exceeded its budget. The original capture failure
            // takes precedence over the cancellation used to terminate the owned Git process.
            try { await Task.WhenAll(output, error).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                // WhenAll observes both readers. Below, surface their original faults or the capture
                // deadline rather than replacing that failure with the cancellation used for cleanup.
            }
            ct.ThrowIfCancellationRequested();
            if (output.IsFaulted) await output;
            if (error.IsFaulted) await error;
            if (failure is OperationCanceledException && deadlineExpired)
                throw new TimeoutException("Git collection exceeded its 30-second deadline.", failure);
            throw;
        }
    }

    private static Task StopGitProcessAsync(Process process, CancellationTokenSource lifetime)
    {
        lifetime.Cancel();
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // The owned process exited between HasExited and Kill.
            }
        }

        try { process.StandardInput.Close(); }
        catch (IOException)
        {
            // Git may close the pipe during shutdown. Continue waiting for the process to exit.
        }
        // Reap the process even when the caller or process lifetime has been cancelled.
        return process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static Process CreateGitProcess(string root, params string[] args)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        // Machine-readable evidence must not inherit presentation or fsmonitor settings from dotfiles.
        foreach (var setting in new[]
        {
            "core.fsmonitor=false", "color.diff=false",
            "diff.mnemonicPrefix=false", "diff.noprefix=false", "diff.srcPrefix=a/", "diff.dstPrefix=b/",
        })
        {
            process.StartInfo.ArgumentList.Add("-c");
            process.StartInfo.ArgumentList.Add(setting);
        }
        if (!OperatingSystem.IsWindows() && args is ["diff", ..])
        {
            // Honor the actual executable bit on Unix; Windows does not expose Unix modes.
            process.StartInfo.ArgumentList.Add("-c");
            process.StartInfo.ArgumentList.Add("core.filemode=true");
        }
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.StartInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        return process;
    }
    private static async Task<byte[]> ReadBounded(Stream stream, int maximumBytes, CancellationTokenSource lifetime)
    {
        using var bytes = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (true)
            {
                var length = Math.Min(buffer.Length, maximumBytes + 1 - (int)bytes.Length);
                var read = await stream.ReadAsync(buffer.AsMemory(0, length), lifetime.Token);
                if (read == 0) return bytes.ToArray();
                if (bytes.Length + read > maximumBytes) throw new InvalidOperationException("Git output exceeded its configured size limit.");
                bytes.Write(buffer, 0, read);
            }
        }
        catch
        {
            lifetime.Cancel();
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
