using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.RepositoryTooling;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>A pinned repository snapshot and its canonical changed-path inventory.</summary>
internal sealed record RepositoryChangeSet(string HeadCommit, string BaseCommit, IReadOnlyList<NormalizedDiffPath> Paths, string SourceDigest)
{
    /// <summary>Gets the resolved local comparison revision before taking its merge base with HEAD.</summary>
    internal string ComparisonCommit { get; init; } = BaseCommit;
}

/// <summary>Collects a deterministic, bounded Git change inventory for local development and workflow events.</summary>
internal sealed class RepositoryGitChanges
{
    private const int MaximumOutputBytes = 16 * 1024 * 1024;
    private const int MaximumErrorBytes = 64 * 1024;
    private static readonly TimeSpan GitShutdownTimeout = TimeSpan.FromSeconds(5);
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
        var baseSha = await ResolveCommitAsync(root, baseRevision, ct);
        var merge = await GitText(root, ct, "merge-base", baseSha, head);
        var paths = new List<NormalizedDiffPath>();
        paths.AddRange(ParseNameStatus(await GitBytes(root, ct, "diff", "--no-ext-diff", "--no-textconv", "--name-status", "-z", "--find-renames", "--find-copies", "--find-copies-harder", merge, head, "--")));
        paths.AddRange(ParseNameStatus(await GitBytes(root, ct, "diff", "--no-ext-diff", "--no-textconv", "--name-status", "-z", "--find-renames", "--find-copies", "--find-copies-harder", "--cached", head, "--")));
        paths.AddRange(ParseNameStatus(await GitBytes(root, ct, "diff", "--no-ext-diff", "--no-textconv", "--name-status", "-z", "--find-renames", "--find-copies", "--find-copies-harder", "--")));
        var untracked = await GitBytes(root, ct, "ls-files", "--others", "--exclude-standard", "-z");
        foreach (var path in ParsePathList(untracked)) paths.Add(new NormalizedDiffPath(path, "added"));
        var normalized = Canonicalize(paths);
        var digest = await ComputeLocalDigest(root, head, merge, normalized, ct);
        return new(head, merge, normalized, digest) { ComparisonCommit = baseSha };
    }

    /// <summary>Resolves the requested comparison revision independently of its merge base with HEAD.</summary>
    internal static Task<string> ResolveLocalBaseAsync(string root, string revision, CancellationToken cancellationToken)
    {
        ValidateBaseRevision(revision);
        return ResolveCommitAsync(root, revision, cancellationToken);
    }

    private static Task<string> ResolveCommitAsync(string root, string revision, CancellationToken cancellationToken) =>
        GitText(root, cancellationToken, "rev-parse", "--verify", revision + "^{commit}");

    /// <summary>Lists ignored worktree inputs, excluding the local validator's output inside the test results tree.</summary>
    internal static async Task<IReadOnlyList<string>> ListIgnoredPathsAsync(string root, CancellationToken cancellationToken)
    {
        var paths = ParseFields(await GitBytes(root, cancellationToken, "ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z"));
        var directories = paths.Where(path => path.EndsWith('/')).ToArray();
        if (directories.Length > 0)
        {
            // --directory can report an unignored parent alongside a nested ignored directory or file.
            var request = StrictUtf8.GetBytes(string.Join('\0', directories) + '\0');
            // check-ignore exits with 1 when none of the supplied directories match.
            var checkedDirectories = await GitBytes(root, cancellationToken, request, acceptedExitCode: 1, "check-ignore", "-z", "--stdin");
            var ignored = ParseFields(checkedDirectories)
                .ToHashSet(StringComparer.Ordinal);
            paths.RemoveAll(path => path.EndsWith('/') && !ignored.Contains(path));
        }

        var resultsDirectory = RepositoryEvidenceOutputLayout.TestResultsDirectory;
        var comparison = RepositoryPackageProjectPaths.PathComparison;
        var resultsPrefix = resultsDirectory + "/";
        if (!paths.Any(path => path.StartsWith(resultsPrefix, comparison)))
            return paths;

        // Package discovery can read ignored projects elsewhere in TestResults. Exclude the large
        // validator scratch subtree in Git, then filter the six retained archives by exact filename.
        var literal = comparison == StringComparison.OrdinalIgnoreCase ? "icase,top,literal" : "top,literal";
        var scratchPath = RepositoryEvidenceOutputLayout.LocalManagedDirectory + "/" +
            RepositoryPackageProjectPaths.LocalEvidenceScratchName;
        var testResults = await GitBytes(root, cancellationToken, "ls-files", "--others", "--ignored", "--exclude-standard", "-z", "--",
            $":({literal}){resultsDirectory}", $":(exclude,{literal}){scratchPath}");
        paths.RemoveAll(path => path.StartsWith(resultsPrefix, comparison));
        var localPrefix = RepositoryEvidenceOutputLayout.LocalManagedDirectory + "/";
        var retainedArchives = LocalEvidenceArchive.RetainedArchiveFileNames
            .Select(name => localPrefix + name)
            .ToHashSet(StringComparer.FromComparison(comparison));
        paths.AddRange(ParseFields(testResults).Where(path => !retainedArchives.Contains(path)));
        return paths;
    }

    internal async Task<RepositoryChangeSet> CollectEventAsync(string repository, string eventFile, string eventName, string? workflowSha, CancellationToken ct)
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

    private static async Task<IReadOnlyList<NormalizedDiffPath>> Diff(string root, string @base, string head, CancellationToken ct)
    {
        var actual = await GitText(root, ct, "rev-parse", "--verify", head + "^{commit}");
        if (!actual.Equals(head, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Event head cannot be resolved to the requested commit.");
        await GitText(root, ct, "cat-file", "-e", @base + "^{commit}");
        return ParseNameStatus(await GitBytes(root, ct, "diff", "--no-ext-diff", "--no-textconv", "--name-status", "-z", "--find-renames", "--find-copies", "--find-copies-harder", @base, head, "--"));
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
    /// <summary>Reads build directories that Git reports as wholly ignored in this checkout.</summary>
    internal static async Task<IReadOnlySet<string>> ReadIgnoredBuildDirectoriesAsync(string root, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("Cannot read ignored build directories without the worktree.");
        var status = await GitBytes(root, token, RepositoryPackageProjectPaths.GitIgnoredBuildDirectoriesArguments());
        return RepositoryPackageProjectPaths.ParseIgnoredBuildDirectories(StrictUtf8.GetString(status));
    }

    private static async Task<string> GitText(string root, CancellationToken ct, params string[] args) => StrictUtf8.GetString(await GitBytes(root, ct, args)).Trim();
    private static Task<byte[]> GitBytes(string root, CancellationToken ct, params string[] args) =>
        GitBytes(root, ct, ReadOnlyMemory<byte>.Empty, null, args);

    private static async Task<byte[]> GitBytes(string root, CancellationToken ct, ReadOnlyMemory<byte> input,
        int? acceptedExitCode, params string[] args)
    {
        ct.ThrowIfCancellationRequested();
        using var process = new Process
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
        if (!process.Start()) throw new InvalidOperationException("Could not start Git.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var captureCancellation = new CancellationTokenSource();
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        // Reader cancellation must not manufacture a successful drain while a child still holds a pipe.
        var output = ReadBoundedAsync(process.StandardOutput.BaseStream, MaximumOutputBytes, timeout, captureCancellation.Token);
        var error = ReadBoundedAsync(process.StandardError.BaseStream, MaximumErrorBytes, timeout, captureCancellation.Token);
        var capture = Task.WhenAll(output, error);
        try
        {
            if (!input.IsEmpty)
                await process.StandardInput.BaseStream.WriteAsync(input, timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            var (bytes, stderr) = RequireCompleteOutput(await capture.WaitAsync(timeout.Token));
            if (process.ExitCode != 0 && process.ExitCode != acceptedExitCode)
                throw new InvalidOperationException("Git command failed: " + StrictUtf8.GetString(stderr));
            return bytes;
        }
        catch (Exception failure)
        {
            var deadlineExpired = timeout.IsCancellationRequested;
            timeout.Cancel();
            await EvidenceProcessShutdown.ConfirmAsync(process, [output, error], GitShutdownTimeout);
            ct.ThrowIfCancellationRequested();
            RequireCompleteOutput(await capture);
            if (failure is OperationCanceledException && deadlineExpired)
                throw new TimeoutException("Git collection exceeded its 30-second deadline.", failure);
            throw;
        }
        finally
        {
            captureCancellation.Cancel();
        }
    }

    private static (byte[] Output, byte[] Error) RequireCompleteOutput(byte[]?[] capture)
    {
        var output = capture[0];
        var error = capture[1];
        if (output is null || error is null)
            throw new InvalidOperationException("Git output exceeded its configured size limit.");
        return (output, error);
    }

    /// <summary>Captures bounded Git output, continuing to discard excess bytes until end-of-stream.</summary>
    /// <param name="stream">The redirected Git output stream.</param>
    /// <param name="maximumBytes">Maximum accepted payload size.</param>
    /// <param name="commandLifetime">Command deadline canceled when reading fails.</param>
    /// <param name="captureCancellationToken">Independent capture cancellation after cleanup is checked.</param>
    /// <returns>The captured bytes, or null when the limit was exceeded and the pipe has closed.</returns>
    internal static async Task<byte[]?> ReadBoundedAsync(Stream stream, int maximumBytes,
        CancellationTokenSource commandLifetime, CancellationToken captureCancellationToken)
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
                    commandLifetime.Cancel();
                    continue;
                }
                bytes.Write(buffer, 0, read);
            }
        }
        catch when (!captureCancellationToken.IsCancellationRequested)
        {
            commandLifetime.Cancel();
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
