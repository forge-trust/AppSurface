using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.RepositoryTooling;
using static ForgeTrust.AppSurface.Evidence.Validation.RepositoryGitReader;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Positive matches from a single scoped status, valid only within the current fingerprint.</summary>
/// <param name="Confirmed">Exact porcelain directory names, including trailing slashes.</param>
/// <param name="BuildDirectories">Only wholly ignored bin and obj roots, without trailing slashes.</param>
/// <param name="HeadCommit">Full object ID observed with this status, or null for an unborn or unknown HEAD.</param>
internal sealed record IgnoredDirectoryInventory(IReadOnlySet<string> Confirmed, IReadOnlySet<string> BuildDirectories,
    string? HeadCommit);

/// <summary>Collects ignored inputs and build directories for a single local evidence fingerprint.</summary>
/// <remarks>Only positive matches from this checkout can be reused. Re-read the inventory for each fingerprint.</remarks>
internal static class LocalEvidenceIgnoredPaths
{
    /// <summary>Lists ignored worktree inputs, excluding the local validator's output inside the test results tree.</summary>
    /// <param name="root">Worktree root.</param>
    /// <param name="cancellationToken">Cancels Git and managed-output inventory.</param>
    /// <param name="inventory">Optional status from this same fingerprint. Only exact positive matches are conclusive.</param>
    internal static async Task<IReadOnlyList<string>> ListAsync(string root, CancellationToken cancellationToken,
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

    /// <summary>Reads build directories that Git reports as wholly ignored in this checkout.</summary>
    internal static async Task<IReadOnlySet<string>> ReadBuildDirectoriesAsync(string root, CancellationToken token) =>
        (await ReadDirectoriesAsync(root, token)).BuildDirectories;

    /// <summary>Reads build directories and any other ignored directories Git confirms in the same query.</summary>
    /// <remarks>Always collect a fresh status for each fingerprint, including rechecks after admission.</remarks>
    internal static async Task<IgnoredDirectoryInventory> ReadDirectoriesAsync(string root, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("Cannot read ignored build directories without the worktree.");
        var status = await GitBytes(root, token, RepositoryPackageProjectPaths.GitIgnoredBuildDirectoriesArguments(includeHead: true));
        return ParseDirectoryStatus(status);
    }

    /// <summary>Reads the optional HEAD and exact ignored directory names from a scoped porcelain v2 status.</summary>
    /// <param name="status">Complete NUL-delimited output with rename detection disabled.</param>
    /// <remarks>Branch names can contain non-UTF-8 bytes. Decode only the object ID and file records.</remarks>
    internal static IgnoredDirectoryInventory ParseDirectoryStatus(ReadOnlySpan<byte> status)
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
}
