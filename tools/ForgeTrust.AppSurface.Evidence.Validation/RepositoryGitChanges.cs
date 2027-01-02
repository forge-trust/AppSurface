using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Contracts;
using static ForgeTrust.AppSurface.Evidence.Validation.RepositoryGitReader;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>A pinned repository snapshot and its canonical changed-path inventory.</summary>
internal sealed record RepositoryChangeSet(string HeadCommit, string BaseCommit, IReadOnlyList<NormalizedDiffPath> Paths, string SourceDigest)
{
    /// <summary>Gets the resolved local comparison revision before taking its merge base with HEAD.</summary>
    internal string ComparisonCommit { get; init; } = BaseCommit;

    /// <summary>Gets the verified HEAD when both local tracked diffs were empty. A hint for a fresh status query only.</summary>
    internal string? CleanTrackedHead { get; init; }
}

/// <summary>Collects a deterministic, bounded Git change inventory for local development and workflow events.</summary>
internal sealed class RepositoryGitChanges
{
    private const int MaximumTrackedStatusBytes = 8 * 1024;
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
            var targetBase = RequireObjectId(pr.GetProperty("base").GetProperty("sha").GetString());
            head = RequireObjectId(pr.GetProperty("head").GetProperty("sha").GetString());
            await GitText(root, ct, "cat-file", "-e", targetBase + "^{commit}");
            @base = await GitText(root, ct, "merge-base", targetBase, head);
            paths = await Diff(root, @base, head, ct);
        }
        else if (eventName == "push")
        {
            @base = RequireObjectId(data.GetProperty("before").GetString());
            head = RequireObjectId(data.TryGetProperty("after", out var after) ? after.GetString() : workflowSha);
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
            head = RequireObjectId(workflowSha ?? data.GetProperty("after").GetString());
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
        var head = RequireObjectId(await GitText(root, ct, "--no-replace-objects", "rev-parse", "--verify", "HEAD^{commit}"));
        var target = RequireObjectId(await GitText(root, ct, "--no-replace-objects", "rev-parse", "--verify", "--end-of-options", targetRevision + "^{commit}"));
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
        var target = RequireObjectId(pullRequest.GetProperty("base").GetProperty("sha").GetString());
        var head = RequireObjectId(pullRequest.GetProperty("head").GetProperty("sha").GetString());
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
        return RequireObjectId(result);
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

    private static bool IsZero(string sha) => sha.All(c => c == '0');
    private static string ResolveFallbackHead(string head, string? workflowSha) => IsZero(head) ? RequireObjectId(workflowSha) : head;
    private static Task<string> EmptyTree(string root, CancellationToken ct) => GitText(root, ct, "hash-object", "-t", "tree", "--stdin");
    private static List<string> ParsePathList(ReadOnlySpan<byte> data) => ParseFields(data).Select(ValidatePath).ToList();

    private static async Task<string> GitText(string root, CancellationToken ct, params string[] args) => StrictUtf8.GetString(await GitBytes(root, ct, args)).Trim();
}
