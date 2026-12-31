using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.RepositoryTooling;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>A pinned repository snapshot and its canonical changed-path inventory.</summary>
internal sealed record RepositoryChangeSet(string HeadCommit, string BaseCommit, IReadOnlyList<NormalizedDiffPath> Paths, string SourceDigest)
{
    /// <summary>Gets the resolved local comparison revision before taking its merge base with HEAD.</summary>
    internal string ComparisonCommit { get; init; } = BaseCommit;

    /// <summary>Gets the verified HEAD when both local tracked diffs were empty. A hint for a fresh status query only.</summary>
    internal string? CleanTrackedHead { get; init; }
}

/// <summary>A pinned regular-file blob identity and its Git executable mode.</summary>
internal sealed record RepositoryTreeBlob(string ObjectId, bool IsExecutable);

/// <summary>Associates a pinned path-policy commit with the file inventory read from its tree.</summary>
/// <param name="Commit">The full Git commit ID used to read the inventory.</param>
/// <param name="Files">Blob IDs and executable modes indexed by normalized repository-relative path.</param>
internal sealed record RepositoryTreeSnapshot(string Commit, IReadOnlyDictionary<string, RepositoryTreeBlob> Files);

/// <summary>Collects a deterministic, bounded Git change inventory for local development and workflow events.</summary>
internal sealed class RepositoryGitChanges
{
    private const int MaximumOutputBytes = 16 * 1024 * 1024;
    private const int MaximumErrorBytes = 64 * 1024;
    private const int MaximumTrackedStatusBytes = 8 * 1024;
    private const long MaximumPathPolicyMaterializedBytes = 512L * 1024 * 1024;
    private const int MaximumCatFileHeaderBytes = 256;
    private const int GitDeadlineSeconds = 30;
    private static readonly TimeSpan GitShutdownTimeout = TimeSpan.FromSeconds(5);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly (IReadOnlyList<NormalizedDiffPath> Paths, string PatchDigest) EmptyDiff =
        (Array.Empty<NormalizedDiffPath>(), EvidenceDigest.Sha256([]));

    /// <summary>Rejects index flags that can hide tracked edits from Git while a build reads the working tree.</summary>
    /// <param name="root">The checkout used by the build or local evidence collector.</param>
    /// <param name="ct">Cancels the index query.</param>
    internal static async Task VerifyIndexFlagsAsync(string root, CancellationToken ct)
    {
        foreach (var entry in ParseFields(await GitBytes(root, ct, "ls-files", "-v", "-z")))
            ValidateIndexEntry(entry);
    }

    private static void ValidateIndexEntry(string entry)
    {
        if (entry.Length < 3 || entry[1] != ' ') throw new FormatException("Malformed Git inventory record.");
        // These flags can make diff/status omit tracked bytes that a local build still reads.
        if (char.IsAsciiLetterLower(entry[0]) || entry[0] == 'S')
            throw new InvalidOperationException("Local evidence cannot bind tracked source with assume-unchanged or skip-worktree flags. Clear those flags explicitly before collecting evidence.");
    }

    /// <summary>
    /// Binds committed, staged, unstaged and nonignored untracked changes to a local source digest.
    /// Git observes executable bits on Unix and uses its configured file-mode behavior on Windows.
    /// </summary>
    /// <param name="repository">Worktree root.</param>
    /// <param name="baseRevision">Comparison commit or ref to resolve for this observation.</param>
    /// <param name="ct">Cancels Git queries and file hashing.</param>
    /// <remarks>A full comparison ID can be checked against the live HEAD in one status query.
    /// A symbolic or abbreviated revision still needs independent resolution.</remarks>
    internal Task<RepositoryChangeSet> CollectLocalAsync(string repository, string baseRevision, CancellationToken ct) =>
        CollectLocalAsync(repository, baseRevision, ct, IsFullObjectId(baseRevision) ? baseRevision : null);

    /// <summary>Collects the same source digest with a hint about the expected tracked state.</summary>
    /// <param name="repository">Worktree root.</param>
    /// <param name="baseRevision">Comparison commit or ref to resolve for this observation.</param>
    /// <param name="ct">Cancels Git queries and file hashing.</param>
    /// <param name="cleanTrackedHead">Expected clean HEAD, or null to go directly to the diffs after a tracked edit.
    /// Only a complete, fresh Git status matching that commit can establish that both patches are still empty.</param>
    internal async Task<RepositoryChangeSet> CollectLocalAsync(string repository, string baseRevision, CancellationToken ct,
        string? cleanTrackedHead)
    {
        ValidationInputs.Revision(baseRevision, "--base");
        var root = Path.GetFullPath(repository);
        var untracked = await ReadLocalInventoryAsync(root, ct);
        var stillClean = cleanTrackedHead is not null && await HasCleanTrackedHeadAsync(root, cleanTrackedHead, ct);
        var head = stillClean ? cleanTrackedHead! : await GitText(root, ct, "rev-parse", "--verify", "HEAD^{commit}");
        // Source rechecks use a pinned comparison commit. An exact match has already been resolved
        // by the HEAD probe above. Always resolve symbolic revisions afresh so a moved ref is visible.
        var baseSha = baseRevision == head ? head : await ResolveCommitAsync(root, baseRevision, ct);
        var merge = baseSha == head ? head : await GitText(root, ct, "merge-base", baseSha, head);
        var paths = new List<NormalizedDiffPath>();
        if (merge != head)
            paths.AddRange(await ReadNameStatusAsync(root, ct, [merge, head]));
        var staged = stillClean ? EmptyDiff : await ReadLocalDiffAsync(root, ["--cached", head], ct);
        var unstaged = stillClean ? EmptyDiff : await ReadLocalDiffAsync(root, [], ct);
        paths.AddRange(staged.Paths);
        paths.AddRange(unstaged.Paths);
        foreach (var path in ParsePathList(untracked)) paths.Add(new NormalizedDiffPath(path, "added"));
        var normalized = Canonicalize(paths);

        // Retained proofs bind the comparison and patch digests in this exact order.
        // Hash the same NUL-delimited inventory that supplied this observation's paths.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(hash, head);
        Add(hash, merge);
        Add(hash, staged.PatchDigest);
        Add(hash, unstaged.PatchDigest);
        Add(hash, EvidenceDigest.Sha256(untracked));
        await AppendLocalPathsAsync(hash, root, normalized, ct);
        return new(head, merge, normalized, Convert.ToHexStringLower(hash.GetHashAndReset()))
        {
            ComparisonCommit = baseSha,
            CleanTrackedHead = staged.Paths.Count == 0 && unstaged.Paths.Count == 0 ? head : null,
        };
    }

    private static bool IsFullObjectId(string? value) => value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);

    // One live observation replaces rev-parse and two empty diff listings. Never parse paths
    // from status. Any tracked record, changed HEAD or oversized listing needs the normal diffs.
    private static async Task<bool> HasCleanTrackedHeadAsync(string root, string head, CancellationToken ct)
    {
        var status = await RunGitAsync(root,
            ["status", "--porcelain=v2", "--branch", "--no-ahead-behind", "--no-renames",
                "--ignore-submodules=none", "--untracked-files=no", "-z"], ct,
            async (stream, _, token) => new GitOutput(
                await ReadBoundedAsync(stream, MaximumTrackedStatusBytes, static () => { }, token) ?? []));
        return MatchesCleanTrackedHead(status, head);
    }

    /// <summary>Recognizes only a complete NUL-delimited porcelain v2 header for the expected commit.</summary>
    /// <remarks>Branch names may contain non-UTF-8 bytes. Compare the object ID and record tags as bytes.
    /// Staged, unstaged, unmerged and submodule records all require full patch collection.</remarks>
    internal static bool MatchesCleanTrackedHead(ReadOnlySpan<byte> status, string head)
    {
        if (!IsFullObjectId(head)) return false;
        var prefix = StrictUtf8.GetBytes($"# branch.oid {head}\0# branch.head ");
        if (!status.StartsWith(prefix) || status[^1] != 0) return false;
        var remaining = status[prefix.Length..];
        var branchEnd = remaining.IndexOf((byte)0);
        if (branchEnd <= 0) return false;
        remaining = remaining[(branchEnd + 1)..];
        while (!remaining.IsEmpty)
        {
            if (!remaining.StartsWith("# branch.upstream "u8) && !remaining.StartsWith("# branch.ab "u8))
                return false;
            remaining = remaining[(remaining.IndexOf((byte)0) + 1)..];
        }
        return true;
    }

    /// <summary>Checks index visibility and lists untracked files in one Git invocation per source observation.</summary>
    /// <param name="root">Absolute worktree root.</param>
    /// <param name="ct">Cancels both the combined query and any fallback.</param>
    /// <param name="combinedLimit">Maximum combined bytes. Tests can lower this to exercise the separate listings.</param>
    /// <returns>The original NUL-delimited untracked names in Git order, without status tags.</returns>
    /// <remarks>Never cache this result between observations. If tags and names together exceed the
    /// output cap, discard the partial inventory and apply the original limit to each listing separately.</remarks>
    internal static async Task<byte[]> ReadLocalInventoryAsync(string root, CancellationToken ct, int combinedLimit = MaximumOutputBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(combinedLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(combinedLimit, MaximumOutputBytes);
        var overflow = false;
        var tagged = await RunGitAsync(root, ["ls-files", "-v", "--cached", "--others", "--exclude-standard", "-z"], ct,
            async (stream, _, token) =>
            {
                // Drain to the deadline so errors or cancellation still fail the command before fallback.
                var bytes = await ReadBoundedAsync(stream, combinedLimit, () => overflow = true, token);
                return new GitOutput(bytes ?? []);
            });
        if (overflow)
            tagged = await GitBytes(root, ct, "ls-files", "-v", "-z");

        using var names = new MemoryStream();
        foreach (var entry in ParseFields(tagged))
        {
            ValidateIndexEntry(entry);
            if (entry[0] != '?') continue;
            names.Write(StrictUtf8.GetBytes(entry[2..]));
            names.WriteByte(0);
        }
        return overflow ? await GitBytes(root, ct, "ls-files", "--others", "--exclude-standard", "-z") : names.ToArray();
    }

    /// <summary>Resolves the requested comparison revision independently of its merge base with HEAD.</summary>
    /// <remarks>Only a literal full ID equal to the HEAD observed in this fingerprint's scoped status
    /// needs no further resolution. Never use the scoped path records to infer a clean checkout.</remarks>
    internal static Task<string> ResolveLocalBaseAsync(string root, string revision, CancellationToken cancellationToken,
        IgnoredDirectoryInventory? inventory = null)
    {
        ValidationInputs.Revision(revision, "--base");
        cancellationToken.ThrowIfCancellationRequested();
        return inventory?.HeadCommit == revision
            ? Task.FromResult(revision)
            : ResolveCommitAsync(root, revision, cancellationToken);
    }

    private static Task<string> ResolveCommitAsync(string root, string revision, CancellationToken cancellationToken) =>
        GitText(root, cancellationToken, "rev-parse", "--verify", revision + "^{commit}");

    /// <summary>Lists tracked and non-ignored untracked paths whose filesystem entries can affect a local build.</summary>
    internal static async Task<IReadOnlyList<string>> ListVisibleWorktreePathsAsync(string root, CancellationToken token) =>
        ParsePathList(await GitBytes(root, token, "ls-files", "--cached", "--others", "--exclude-standard", "-z"));

    /// <summary>Lists ignored worktree inputs, excluding the local validator's output inside the test results tree.</summary>
    /// <param name="root">Worktree root.</param>
    /// <param name="cancellationToken">Cancels Git and managed-output inventory.</param>
    /// <param name="inventory">Optional status from this same fingerprint. Only exact positive matches are conclusive.</param>
    internal static async Task<IReadOnlyList<string>> ListIgnoredPathsAsync(string root, CancellationToken cancellationToken,
        IgnoredDirectoryInventory? inventory = null)
    {
        var paths = ParseFields(await GitBytes(root, cancellationToken, "ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z"));
        // Handle TestResults separately. Whether its collapsed directory matches check-ignore
        // cannot tell us which files are inputs.
        var resultsDirectory = RepositoryEvidenceOutputLayout.TestResultsDirectory;
        var comparison = RepositoryPackageProjectPaths.PathComparison;
        var resultsPrefix = resultsDirectory + "/";
        var collapsedResults = paths.Contains(resultsPrefix, StringComparer.Ordinal);
        var resultEntries = paths.RemoveAll(path => path.StartsWith(resultsPrefix, comparison));
        // A scoped status can confirm ignored ancestors too. Never infer visibility from an
        // absent match or apply a parent's classification to a child.
        bool NeedsCheck(string path) => path.EndsWith('/') && inventory?.Confirmed.Contains(path) != true;
        var directories = paths.Where(NeedsCheck).ToArray();
        if (directories.Length > 0)
        {
            // --directory can report an unignored parent alongside a nested ignored directory or file.
            var request = StrictUtf8.GetBytes(string.Join('\0', directories) + '\0');
            // check-ignore exits with 1 when none of the supplied directories match.
            var checkedDirectories = await RunGitAsync(root, ["check-ignore", "-z", "--stdin"], cancellationToken,
                CaptureGitOutputAsync, exitOneIsSuccess: true, standardInput: request);
            var ignored = ParseFields(checkedDirectories)
                .ToHashSet(StringComparer.Ordinal);
            paths.RemoveAll(path => NeedsCheck(path) && !ignored.Contains(path));
        }

        if (resultEntries == 0 || (resultEntries == 1 && collapsedResults && ContainsOnlyManagedOutputs(root, cancellationToken)))
            return paths;

        // Package discovery can read ignored projects elsewhere in TestResults. Exclude the large
        // validator scratch subtree in Git, then filter the six retained archives by exact filename.
        var literal = comparison == StringComparison.OrdinalIgnoreCase ? "icase,top,literal" : "top,literal";
        var scratchPath = RepositoryEvidenceOutputLayout.LocalManagedDirectory + "/" +
            RepositoryPackageProjectPaths.LocalEvidenceScratchName;
        var testResults = await GitBytes(root, cancellationToken, "ls-files", "--others", "--ignored", "--exclude-standard", "-z", "--",
            $":({literal}){resultsDirectory}", $":(exclude,{literal}){scratchPath}");
        var localPrefix = RepositoryEvidenceOutputLayout.LocalManagedDirectory + "/";
        var retainedArchives = LocalEvidenceArchive.RetainedArchiveFileNames
            .Select(name => localPrefix + name)
            .ToHashSet(StringComparer.FromComparison(comparison));
        paths.AddRange(ParseFields(testResults).Where(path => !retainedArchives.Contains(path)));
        return paths;
    }

    /// <summary>Checks the exact managed layout afresh without descending into scratch or following links.</summary>
    /// <remarks>Any other entry or an inconclusive read requires the file-level Git inventory.</remarks>
    private static bool ContainsOnlyManagedOutputs(string root, CancellationToken token)
    {
        try
        {
            var parts = RepositoryEvidenceOutputLayout.LocalManagedDirectory.Split('/');
            var directory = new DirectoryInfo(PathUtils.PathUnder(root, parts[0]));
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            foreach (var part in parts.Skip(1))
            {
                token.ThrowIfCancellationRequested();
                if (directory.EnumerateFileSystemInfos().Take(2).ToArray() is not [DirectoryInfo child] ||
                    child.Name != part || child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return false;
                directory = child;
            }

            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                if (entry is DirectoryInfo
                    ? entry.Name != RepositoryPackageProjectPaths.LocalEvidenceScratchName
                    : !LocalEvidenceArchive.RetainedArchiveFileNames.Contains(entry.Name, StringComparer.Ordinal))
                    return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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
        ValidationInputs.Revision(targetRevision, "--base");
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
        // merge-base resolves both inputs as commits and returns the actual base object. Both callers
        // bind head to the checkout's verified commit. Keep the event check after the diff to catch drift.
        var @base = await UniqueMergeBaseAsync(repository, target, head, ct);
        var paths = await ReadNameStatusAsync(repository, ct, [@base, head], "--no-replace-objects");
        return new(head, @base, paths, DigestInventory(head, @base, paths));
    }

    private static async Task<string> UniqueMergeBaseAsync(string repository, string target, string head, CancellationToken ct)
    {
        var result = await GitText(repository, ct, "--no-replace-objects", "merge-base", "--all", target, head);
        if (result.Contains('\n')) throw new InvalidOperationException("Path policy requires exactly one merge base. Rebase the comparison or choose an unambiguous target ref.");
        return Commit(result);
    }

    /// <summary>Reads the pinned tree's normalized file inventory without consulting the checkout.</summary>
    /// <param name="repository">The Git repository from which to read the tree.</param>
    /// <param name="commit">The full commit ID to read.</param>
    /// <param name="ct">Cancels the Git tree read.</param>
    /// <returns>The pinned commit and the regular files in its tree.</returns>
    internal static async Task<RepositoryTreeSnapshot> ReadPathPolicyTreeAsync(string repository, string commit, CancellationToken ct)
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
        return new(pinnedCommit, result);
    }

    /// <summary>Reads a committed blob exactly as a materialized snapshot contains it.</summary>
    internal static Task<byte[]> ReadPathPolicyBlobBytesAsync(string repository, string commit, string path, CancellationToken ct) =>
        GitBytes(repository, ct, "--no-replace-objects", "cat-file", "blob", Commit(commit) + ":" + ValidatePath(path));

    /// <summary>Reads a committed text blob as UTF-8 or a BOM-marked Unicode encoding.</summary>
    internal static async Task<string> ReadPathPolicyBlobAsync(string repository, string commit, string path, CancellationToken ct) =>
        DecodePathPolicyBlob(await ReadPathPolicyBlobBytesAsync(repository, commit, path, ct));

    /// <summary>Decodes committed bytes with the same strict encoding checks for batch and individual reads.</summary>
    internal static string DecodePathPolicyBlob(byte[] bytes)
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
    internal static async Task<string> DiffPathPolicyLinesAsync(string scratch, string before, string after, CancellationToken ct)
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
    internal static async Task MaterializePathPolicyTreeAsync(string repository, RepositoryTreeSnapshot snapshot,
        string destination, string scratch, CancellationToken ct)
    {
        var root = Path.GetFullPath(repository);
        var pinnedCommit = Commit(snapshot.Commit);
        var blobs = new List<PathPolicyBlob>(snapshot.Files.Count);
        foreach (var (path, treeBlob) in snapshot.Files)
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

    /// <summary>Reads distinct pinned blobs for one comparison in a single verified Git batch.</summary>
    /// <param name="repository">Checkout containing both pinned trees.</param>
    /// <param name="objectIds">Full blob identities from the tree inventories, in request order.</param>
    /// <param name="ct">Cancels the entire batch, including pipe cleanup.</param>
    /// <param name="combinedLimit">Maximum retained bytes, normally 16 MiB. Tests may lower the limit.</param>
    /// <returns>Bytes keyed by lowercase identity, or an empty map when individual reads are required.</returns>
    /// <remarks>Only aggregate size triggers fallback. Malformed responses and Git failures abort the scan.</remarks>
    internal static async Task<IReadOnlyDictionary<string, byte[]>> ReadPathPolicyInputBatchAsync(
        string repository, IEnumerable<string> objectIds, CancellationToken ct, int combinedLimit = MaximumOutputBytes)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(combinedLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(combinedLimit, MaximumOutputBytes);
        var blobs = objectIds.Select(Commit).Distinct(StringComparer.Ordinal)
            .Select(id => new PathPolicyBlob(id, id, false)).ToArray();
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

        Stream OpenBuffer(PathPolicyBlob blob, long length)
        {
            if (length > remaining) throw new BatchBudgetExceededException();
            var bytes = new byte[(int)length];
            remaining -= bytes.Length;
            contents.Add(blob.ObjectId, bytes);
            return new MemoryStream(bytes, writable: true);
        }
    }

    private sealed class BatchBudgetExceededException : Exception;

    private static Task MaterializePathPolicyBlobsAsync(string repository, IReadOnlyList<PathPolicyBlob> blobs,
        string staging, CancellationToken ct) =>
        RunPathPolicyBatchAsync(repository, blobs, (stream, token) => ReadCatFileObjectsAsync(stream, blobs, staging, token), ct);

    private static Task RunPathPolicyBatchAsync(string repository, IReadOnlyList<PathPolicyBlob> blobs,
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

    private static async Task WriteCatFileRequestsAsync(Process process, IReadOnlyList<PathPolicyBlob> blobs,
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
    internal static Task ReadCatFileObjectsAsync(Stream output, IReadOnlyList<PathPolicyBlob> blobs,
        string staging, CancellationToken cancellationToken)
    {
        return ReadCatFileObjectsAsync(output, blobs, OpenFile, SetPermissions, cancellationToken);

        Stream OpenFile(PathPolicyBlob blob, long length)
        {
            var fullPath = PathUtils.PathUnder(staging, blob.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            return new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                32768, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }

        void SetPermissions(PathPolicyBlob blob)
        {
            if (!blob.IsExecutable || OperatingSystem.IsWindows()) return;
            var fullPath = PathUtils.PathUnder(staging, blob.Path);
            var mode = File.GetUnixFileMode(fullPath);
            File.SetUnixFileMode(fullPath, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
    }

    private static async Task ReadCatFileObjectsAsync(Stream output, IReadOnlyList<PathPolicyBlob> blobs,
        Func<PathPolicyBlob, long, Stream> open, Action<PathPolicyBlob>? verified, CancellationToken cancellationToken)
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
        string output, CancellationToken cancellationToken, LocalEvidenceOutputClaim? claim = null)
    {
        var root = Path.GetFullPath(repository);
        var patch = await GitBytes(root, cancellationToken, "diff", "--no-ext-diff", "--no-textconv", "--unified=0", baseCommit, "--");
        using var bytes = new MemoryStream();
        bytes.Write(patch);
        foreach (var relative in ParsePathList(await GitBytes(root, cancellationToken, "ls-files", "--others", "--exclude-standard", "-z")))
        {
            if (!paths.Any(path => path.Path == relative)) throw new InvalidOperationException("Local source changed before patch capture.");
            var full = PathUtils.PathUnder(root, relative);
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
        await LocalEvidenceOutputClaim.WriteFileAsync(claim, output, bytes.ToArray(), cancellationToken);
    }

    /// <summary>Lists tracked files matching one Git pathspec, as validated repository-relative paths in index order.</summary>
    /// <param name="repository">The checkout to read.</param>
    /// <param name="pathspec">A Git pathspec such as <c>*.csproj</c>; untracked files are never listed.</param>
    /// <param name="cancellationToken">Stops the bounded Git process.</param>
    internal static async Task<IReadOnlyList<string>> ListTrackedFilesAsync(string repository, string pathspec, CancellationToken cancellationToken) =>
        ParsePathList(await GitBytes(Path.GetFullPath(repository), cancellationToken, "ls-files", "-z", "--", pathspec));

    /// <summary>Reads a bounded scalar identity from Git without a shell.</summary>
    internal static Task<string> ReadIdentityAsync(string repository, CancellationToken cancellationToken, params string[] arguments) =>
        GitText(Path.GetFullPath(repository), cancellationToken, arguments);

    private static async Task<IReadOnlyList<NormalizedDiffPath>> Diff(string root, string @base, string head, CancellationToken ct)
    {
        var actual = await GitText(root, ct, "rev-parse", "--verify", head + "^{commit}");
        if (!actual.Equals(head, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Event head cannot be resolved to the requested commit.");
        await GitText(root, ct, "cat-file", "-e", @base + "^{commit}");
        return await ReadNameStatusAsync(root, ct, [@base, head]);
    }

    // Use the same rename and copy detection for committed, staged and unstaged files.
    // Global Git options precede the subcommand, while comparison arguments belong after it.
    private static async Task<IReadOnlyList<NormalizedDiffPath>> ReadNameStatusAsync(
        string root, CancellationToken ct, string[] comparison, params string[] gitOptions) =>
        ParseNameStatus(await GitBytes(root, ct, [.. gitOptions, "diff", "--no-ext-diff", "--no-textconv",
            "--name-status", "-z", "--find-renames", "--find-copies", "--find-copies-harder", .. comparison, "--"]));

    private static async Task<IReadOnlyList<NormalizedDiffPath>> Inventory(string root, string head, CancellationToken ct)
    {
        await GitText(root, ct, "cat-file", "-e", head + "^{commit}");
        return ParsePathList(await GitBytes(root, ct, "ls-tree", "-r", "--name-only", "-z", head)).Select(path => new NormalizedDiffPath(path, "added")).ToArray();
    }

    // Each comparison has its own patch, even when staging changes no working-file bytes.
    // An empty name-status inventory already tells us that this comparison's patch is empty.
    private static async Task<(IReadOnlyList<NormalizedDiffPath> Paths, string PatchDigest)> ReadLocalDiffAsync(
        string root, string[] comparison, CancellationToken ct)
    {
        var paths = await ReadNameStatusAsync(root, ct, comparison);
        if (paths.Count == 0) return EmptyDiff;
        var patch = await GitBytes(root, ct,
            ["diff", "--binary", "--full-index", "--no-ext-diff", "--no-textconv", .. comparison, "--"]);
        return (paths, EvidenceDigest.Sha256(patch));
    }

    /// <summary>Appends each canonical path followed by the current state of its previous and current names.</summary>
    private static async Task AppendLocalPathsAsync(IncrementalHash hash, string root,
        IReadOnlyList<NormalizedDiffPath> paths, CancellationToken ct)
    {
        foreach (var p in paths)
        {
            AppendPathIdentity(hash, p);
            foreach (var path in p.PreviousPath is null ? new[] { p.Path } : new[] { p.PreviousPath, p.Path })
            {
                // Bound each prefix from the root. A whitespace-only interior component is a valid
                // Git name but cannot stand alone as a PathUnder argument. Check links before descent.
                var cursor = root;
                var hashContent = true;
                foreach (var component in path.AsSpan().Split('/'))
                {
                    cursor = PathUtils.PathUnder(root, path[..component.End]);
                    var linkTarget = new FileInfo(cursor).LinkTarget;
                    if (linkTarget is not null)
                    {
                        Add(hash, "symlink");
                        Add(hash, linkTarget);
                        hashContent = false;
                        break;
                    }
                    if (!File.Exists(cursor) && !Directory.Exists(cursor))
                    {
                        Add(hash, "missing");
                        hashContent = false;
                        break;
                    }
                }
                if (hashContent) Add(hash, Convert.ToHexString(await HashFile(cursor, ct)));
            }
        }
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
        foreach (var path in paths) AppendPathIdentity(hash, path);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Encodes the shared path fields in the order used by both event and local digests.</summary>
    private static void AppendPathIdentity(IncrementalHash hash, NormalizedDiffPath path)
    {
        Add(hash, path.Kind);
        Add(hash, path.Path);
        Add(hash, path.PreviousPath ?? string.Empty);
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

    private static string Commit(string? value) => IsFullObjectId(value)
        ? value!.ToLowerInvariant()
        : throw new FormatException("Event commit SHA must contain exactly 40 or 64 hexadecimal characters.");
    private static bool IsZero(string sha) => sha.All(c => c == '0');
    private static string ResolveFallbackHead(string head, string? workflowSha) => IsZero(head) ? Commit(workflowSha) : head;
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
    /// <summary>Reads build directories that Git reports as wholly ignored in this checkout.</summary>
    internal static async Task<IReadOnlySet<string>> ReadIgnoredBuildDirectoriesAsync(string root, CancellationToken token) =>
        (await ReadIgnoredDirectoriesAsync(root, token)).BuildDirectories;

    /// <summary>Positive matches from a single scoped status, valid only within the current fingerprint.</summary>
    /// <param name="Confirmed">Exact porcelain directory names, including trailing slashes.</param>
    /// <param name="BuildDirectories">Only wholly ignored bin and obj roots, without trailing slashes.</param>
    /// <param name="HeadCommit">Full object ID observed with this status, or null for an unborn or unknown HEAD.</param>
    internal sealed record IgnoredDirectoryInventory(IReadOnlySet<string> Confirmed, IReadOnlySet<string> BuildDirectories,
        string? HeadCommit);

    /// <summary>Reads build directories and any other ignored directories Git confirms in the same query.</summary>
    /// <remarks>Always collect a fresh status for each fingerprint, including rechecks after admission.</remarks>
    internal static async Task<IgnoredDirectoryInventory> ReadIgnoredDirectoriesAsync(string root, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("Cannot read ignored build directories without the worktree.");
        var status = await GitBytes(root, token, RepositoryPackageProjectPaths.GitIgnoredBuildDirectoriesArguments(includeHead: true));
        return ParseIgnoredDirectoryStatus(status);
    }

    /// <summary>Reads the optional HEAD and exact ignored directory names from a scoped porcelain v2 status.</summary>
    /// <param name="status">Complete NUL-delimited output with rename detection disabled.</param>
    /// <remarks>Branch names can contain non-UTF-8 bytes. Decode only the object ID and file records.</remarks>
    internal static IgnoredDirectoryInventory ParseIgnoredDirectoryStatus(ReadOnlySpan<byte> status)
    {
        string? head = null;
        ReadOnlySpan<byte> prefix = "# branch.oid "u8;
        while (status.StartsWith("# "u8))
        {
            var end = status.IndexOf((byte)0);
            if (end < 0) throw new FormatException("Git status header is truncated.");
            if (status.StartsWith(prefix))
            {
                var id = StrictUtf8.GetString(status[prefix.Length..end]);
                if (IsFullObjectId(id)) head = id;
            }
            status = status[(end + 1)..];
        }
        var confirmed = ParseFields(status)
            .Where(entry => entry.StartsWith("! ", StringComparison.Ordinal) && entry.EndsWith('/'))
            .Select(entry => entry[2..]).ToHashSet(StringComparer.Ordinal);
        return new(confirmed, RepositoryPackageProjectPaths.SelectBuildDirectories(confirmed), head);
    }

    private static async Task<string> GitText(string root, CancellationToken ct, params string[] args) => StrictUtf8.GetString(await GitBytes(root, ct, args)).Trim();
    private static Task<byte[]> GitBytes(string root, CancellationToken ct, params string[] args) =>
        RunGitAsync(root, args, ct, CaptureGitOutputAsync);

    private static async Task<GitOutput> CaptureGitOutputAsync(Stream stream, CancellationTokenSource command, CancellationToken captureToken) =>
        new(await ReadBoundedAsync(stream, MaximumOutputBytes, command.Cancel, captureToken));

    private static async Task WriteGitInputAsync(Process process, ReadOnlyMemory<byte> input, CancellationToken token)
    {
        if (!input.IsEmpty)
            await process.StandardInput.BaseStream.WriteAsync(input, token);
        process.StandardInput.Close();
    }

    private static async Task<byte[]> RunGitAsync(string root, string[] args, CancellationToken ct,
        Func<Stream, CancellationTokenSource, CancellationToken, Task<GitOutput>> readOutput,
        Func<Process, CancellationToken, Task>? writeBatchRequests = null, bool exitOneIsSuccess = false,
        ReadOnlyMemory<byte> standardInput = default)
    {
        ct.ThrowIfCancellationRequested();
        using var process = CreateGitProcess(root, args);
        if (!process.Start()) throw new InvalidOperationException("Could not start Git.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var captureCancellation = new CancellationTokenSource();
        timeout.CancelAfter(TimeSpan.FromSeconds(GitDeadlineSeconds));
        // Keep observing output until shutdown confirms closure, even after the command is canceled.
        var output = readOutput(process.StandardOutput.BaseStream, timeout, captureCancellation.Token);
        var error = ReadBoundedAsync(process.StandardError.BaseStream, MaximumErrorBytes, timeout.Cancel, captureCancellation.Token);
        var input = writeBatchRequests?.Invoke(process, timeout.Token) ?? WriteGitInputAsync(process, standardInput, timeout.Token);
        var completion = Task.WhenAll(
            CancelOnPipeFailureAsync(output, timeout),
            CancelOnPipeFailureAsync(input, timeout),
            CancelOnPipeFailureAsync(error, timeout),
            process.WaitForExitAsync(timeout.Token));
        try
        {
            await completion.WaitAsync(timeout.Token);
            var captured = await output;
            captured.ParseFailure?.Throw();
            var (bytes, stderr) = RequireCompleteOutput(captured.Bytes, await error);
            if (process.ExitCode != 0 && !(exitOneIsSuccess && process.ExitCode == 1))
            {
                var command = writeBatchRequests is null ? "command" : "cat-file";
                throw new InvalidOperationException($"Git {command} failed: " + StrictUtf8.GetString(stderr));
            }
            return bytes;
        }
        catch (Exception failure)
        {
            var commandCanceled = timeout.IsCancellationRequested;
            timeout.Cancel();
            // Shutdown confirms both reader tasks have completed before their results are consumed.
            await EvidenceProcessShutdown.ConfirmAsync(process, [output, error], GitShutdownTimeout);
            try { await completion.WaitAsync(GitShutdownTimeout); }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                // Observe the pipe tasks before surfacing the original command or parsing failure.
            }
            ct.ThrowIfCancellationRequested();
            var captured = await output;
            if (captured.ParseFailure?.SourceException is not OperationCanceledException)
                captured.ParseFailure?.Throw();
            if (input.IsFaulted) await input;
            RequireCompleteOutput(captured.Bytes, await error);
            if (failure is OperationCanceledException && commandCanceled)
            {
                var operation = writeBatchRequests is null ? "collection" : "object materialization";
                throw new TimeoutException($"Git {operation} exceeded its {GitDeadlineSeconds}-second deadline.", failure);
            }
            throw;
        }
        finally
        {
            captureCancellation.Cancel();
        }
    }

    private sealed record GitOutput(byte[]? Bytes, ExceptionDispatchInfo? ParseFailure = null);

    private static (byte[] Output, byte[] Error) RequireCompleteOutput(byte[]? output, byte[]? error)
    {
        if (output is null || error is null)
            throw new InvalidOperationException("Git output exceeded its configured size limit.");
        return (output, error);
    }

    private static async Task CancelOnPipeFailureAsync(Task pipe, CancellationTokenSource lifetime)
    {
        try
        {
            await pipe;
        }
        catch
        {
            // Interrupt the other pipes and the process wait so the runner can settle them.
            if (!lifetime.IsCancellationRequested) lifetime.Cancel();
            throw;
        }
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
        if (!OperatingSystem.IsWindows() && args is ["diff" or "status", ..])
        {
            // Honor the actual executable bit on Unix; Windows does not expose Unix modes.
            process.StartInfo.ArgumentList.Add("-c");
            process.StartInfo.ArgumentList.Add("core.filemode=true");
        }
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        foreach (var name in RepositoryGitEnvironment.RepositoryOverrides)
            process.StartInfo.Environment.Remove(name);
        process.StartInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        return process;
    }

    /// <summary>Captures bounded Git output, continuing to discard excess bytes until end-of-stream.</summary>
    /// <param name="stream">The redirected Git output stream.</param>
    /// <param name="maximumBytes">Maximum accepted payload size.</param>
    /// <param name="onOverflow">Signals the first overflow while capture continues draining the pipe.</param>
    /// <param name="captureCancellationToken">Independent capture cancellation after cleanup is checked.</param>
    /// <returns>The captured bytes, or null when the limit was exceeded and the pipe has closed.</returns>
    internal static async Task<byte[]?> ReadBoundedAsync(Stream stream, int maximumBytes,
        Action onOverflow, CancellationToken captureCancellationToken)
    {
        using var bytes = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        var limitExceeded = false;
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), captureCancellationToken);
                if (read == 0) return limitExceeded ? null : bytes.ToArray();
                if (limitExceeded) continue;
                if (bytes.Length + read > maximumBytes)
                {
                    // Preserve the overflow failure while leaving the reader alive to observe closure.
                    limitExceeded = true;
                    onOverflow();
                    continue;
                }
                bytes.Write(buffer, 0, read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
