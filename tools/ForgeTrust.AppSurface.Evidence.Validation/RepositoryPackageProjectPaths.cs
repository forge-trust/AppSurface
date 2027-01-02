using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.RepositoryTooling;

/// <summary>Defines which repository paths the package proof and local evidence fingerprint inspect.</summary>
internal static class RepositoryPackageProjectPaths
{
    private const int MaximumLinkHops = 40;

    /// <summary>The worktree-relative test results directory.</summary>
    internal const string TestResultsDirectory = "TestResults";

    /// <summary>The worktree-relative directory holding managed local evidence.</summary>
    internal const string LocalEvidenceDirectory = TestResultsDirectory + "/repository-evidence/local";

    /// <summary>The name of the validator-owned working directory inside managed local evidence.</summary>
    internal const string LocalEvidenceScratchName = ".scratch";

    /// <summary>Compares repository paths using Windows case folding and ordinal comparison elsewhere.</summary>
    internal static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Lists build directories Git ignores as a whole, leaving tracked and re-included inputs visible.</summary>
    /// <param name="includeHead">Request porcelain v2 with the current commit for a local fingerprint.
    /// Package-only callers use the original porcelain v1 records.</param>
    internal static string[] GitIgnoredBuildDirectoriesArguments(bool includeHead = false) =>
        ["-c", "core.fsmonitor=false", "status",
            .. includeHead ? new[] { "--porcelain=v2", "--branch", "--no-ahead-behind" } : ["--porcelain=v1"],
            "--ignored=matching", "--untracked-files=normal", "--no-renames", "-z", "--",
            ":(glob,icase)**/bin", ":(glob,icase)**/obj"];

    /// <summary>Collects the exact worktree-relative names of ignored build directories from porcelain v1.</summary>
    internal static IReadOnlySet<string> ParseIgnoredBuildDirectories(string status) =>
        SelectBuildDirectories(status.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(entry => entry.StartsWith("!! ", StringComparison.Ordinal) && entry.EndsWith('/'))
            .Select(entry => entry[3..]));

    /// <summary>Restricts Git's confirmed directory names to generated roots, removing the trailing slash.</summary>
    internal static IReadOnlySet<string> SelectBuildDirectories(IEnumerable<string> ignoredDirectories) =>
        ignoredDirectories.Select(directory => directory[..^1])
            .Where(path => Path.GetFileName(path).Equals("bin", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(path).Equals("obj", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Identifies a project candidate by its logical path and the path used to read it.</summary>
    internal readonly record struct Project(string LogicalPath, string ReadPath);

    private sealed record PendingDirectory(string LogicalPath, DirectoryInfo Directory, PendingDirectory? Parent, int Depth);

    /// <summary>Enumerates projects and templates for a fresh package proof under their logical paths.</summary>
    /// <remarks>Skips links it cannot verify within the worktree and directory links back to an ancestor.</remarks>
    /// <param name="repository">The full worktree path.</param>
    /// <param name="ignoredBuildDirectories">Additional build directories that Git confirmed as ignored.</param>
    /// <param name="token">Cancels project discovery.</param>
    internal static IEnumerable<Project> EnumerateProofProjects(string repository, IReadOnlySet<string>? ignoredBuildDirectories,
        CancellationToken token = default)
    {
        var root = NormalizeRepositoryPath(repository);
        return EnumerateProjects(root, ignoredBuildDirectories, (parent, _, entry) => ResolveProofPath(root, parent, entry, token),
            budget: null, token);
    }

    /// <summary>Enumerates projects and templates for a package input fingerprint under their logical paths.</summary>
    /// <remarks>Unverifiable inputs and directory cycles can make the inventory unavailable through the supplied checks.</remarks>
    /// <param name="repository">The full worktree path.</param>
    /// <param name="ignoredBuildDirectories">Additional build directories that Git confirmed as ignored.</param>
    /// <param name="resolvePath">Verifies and resolves each candidate and descended directory or rejects the inventory.</param>
    /// <param name="budget">Checks every visited entry and bounds descent, including through directory cycles.</param>
    /// <param name="token">Cancels project discovery.</param>
    internal static IEnumerable<Project> EnumerateFingerprintProjects(string repository, IReadOnlySet<string>? ignoredBuildDirectories,
        Func<string, FileSystemInfo, string> resolvePath, (Action<string> CountEntry, Action<string, int> CheckDepth) budget,
        CancellationToken token = default) =>
        EnumerateProjects(NormalizeRepositoryPath(repository), ignoredBuildDirectories,
            (_, logicalPath, entry) => resolvePath(logicalPath, entry), budget, token);

    private static string NormalizeRepositoryPath(string repository) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository));

    private static IEnumerable<Project> EnumerateProjects(string repository, IReadOnlySet<string>? ignoredBuildDirectories,
        Func<PendingDirectory, string, FileSystemInfo, string?> resolvePath,
        (Action<string> CountEntry, Action<string, int> CheckDepth)? budget, CancellationToken token)
    {
        var ignoredPaths = new GeneratedDirectoryPaths(repository, ignoredBuildDirectories, token);
        var pending = new Stack<PendingDirectory>();
        pending.Push(new(repository, new DirectoryInfo(repository), null, 0));
        while (pending.TryPop(out var parent))
        {
            token.ThrowIfCancellationRequested();
            foreach (var entry in parent.Directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                var logicalPath = JoinNativeRelativePath(parent.LogicalPath, entry.Name);
                budget?.CountEntry(logicalPath);
                if (entry is DirectoryInfo directory)
                {
                    if (string.Equals(entry.Name, ".git", PathComparison) || ignoredPaths.Contains(logicalPath))
                        continue;

                    var physicalPath = resolvePath(parent, logicalPath, directory);
                    if (physicalPath is null || ignoredPaths.ContainsDirectoryOrAncestor(physicalPath))
                        continue;

                    var depth = parent.Depth + 1;
                    budget?.CheckDepth(logicalPath, depth);
                    var next = physicalPath == directory.FullName ? directory : new DirectoryInfo(physicalPath);
                    pending.Push(new(logicalPath, next, parent, depth));
                    continue;
                }

                if (entry.Name.EndsWith(".csproj", PathComparison) || entry.Name.EndsWith(".csproj.template", PathComparison))
                {
                    var readPath = resolvePath(parent, logicalPath, entry);
                    if (readPath is not null && !ignoredPaths.ContainsDirectoryOrAncestor(readPath))
                        yield return new(logicalPath, readPath);
                }
            }
        }
    }

    // These relative paths come from Git status, filesystem enumeration, or single link-target
    // components. Preserve native filenames, including whitespace-only Unix names, without rebasing.
    private static string JoinNativeRelativePath(string parent, string relativePath) => Path.Join(parent, relativePath);

    private static bool IsAncestor(PendingDirectory parent, string physicalPath, CancellationToken token)
    {
        for (PendingDirectory? ancestor = parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            var ancestorPath = ancestor.Directory.FullName;
            if (physicalPath == ancestorPath || VerifySameDirectory(physicalPath, ancestorPath, token))
                return true;
        }

        return false;
    }

    private static string? ResolveProofPath(string repository, PendingDirectory parent, FileSystemInfo entry, CancellationToken token)
    {
        if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return entry.FullName;

        try
        {
            var target = OperatingSystem.IsWindows() ? ResolveWorktreeLink(repository, entry, token) : ResolveUnixProofLink(repository, entry, token);
            if (target is not null && entry is DirectoryInfo && target != entry.FullName && IsAncestor(parent, target, token))
                return null;

            return target;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string? ResolveUnixProofLink(string repository, FileSystemInfo entry, CancellationToken token)
    {
        var current = Path.GetDirectoryName(entry.FullName)!;
        var pending = new Stack<string>();
        pending.Push(entry.Name);
        var hops = 0;
        while (pending.TryPop(out var component))
        {
            if (component == ".")
                continue;
            if (component == "..")
            {
                if (current == repository)
                    return null;
                current = Path.GetDirectoryName(current)!;
                continue;
            }

            var candidate = JoinNativeRelativePath(current, component);
            var attributes = File.GetAttributes(candidate);
            var isDirectory = attributes.HasFlag(FileAttributes.Directory);
            if (!attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                if (!isDirectory && pending.Count != 0)
                    return null;
                current = candidate;
                continue;
            }

            FileSystemInfo link = isDirectory ? new DirectoryInfo(candidate) : new FileInfo(candidate);
            if (++hops > MaximumLinkHops || link.LinkTarget is not { } target)
                return null;

            if (Path.IsPathRooted(target))
            {
                if (WorktreeRelativePath(repository, target, token) is not { } relative)
                    return null;
                current = repository;
                target = relative;
            }

            // Follow each link before applying a later "..", as Unix does. A trailing separator
            // still requires the resolved object to be a directory.
            if (Path.EndsInDirectorySeparator(target))
                pending.Push(".");
            foreach (var part in target.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Reverse())
                pending.Push(part);
        }

        return current;
    }

    private static string? WorktreeRelativePath(string repository, string path, CancellationToken token)
    {
        repository = NormalizeRepositoryPath(repository);
        // Keep the raw suffix so Unix can follow intermediate links before processing "..".
        var candidate = TrimTrailingDirectorySeparatorsPreservingRoot(path);
        var relativeComponents = new Stack<string>();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (candidate == repository || VerifySameDirectory(candidate, repository, token))
            {
                var relative = string.Join(Path.DirectorySeparatorChar, relativeComponents);
                return relative.Length != 0 && Path.EndsInDirectorySeparator(path)
                    ? relative + Path.DirectorySeparatorChar
                    : relative;
            }

            var name = Path.GetFileName(candidate);
            var parent = Path.GetDirectoryName(candidate);
            if (name.Length == 0 || parent is null || parent == candidate)
                return null;

            relativeComponents.Push(name);
            candidate = parent;
        }
    }

    private static string TrimTrailingDirectorySeparatorsPreservingRoot(string path)
    {
        var rootLength = Path.GetPathRoot(path)?.Length ?? 0;
        var length = path.Length;
        while (length > rootLength && (path[length - 1] == Path.DirectorySeparatorChar
            || path[length - 1] == Path.AltDirectorySeparatorChar))
            length--;

        return length == path.Length ? path : path[..length];
    }

    /// <summary>Resolves in-worktree link chains whose targets can be verified without lexical aliasing.</summary>
    /// <param name="repository">The full worktree path used to verify and rebase a target.</param>
    /// <param name="link">The first link in the chain.</param>
    /// <param name="token">Cancels filesystem spelling checks.</param>
    internal static string? ResolveWorktreeLink(string repository, FileSystemInfo link, CancellationToken token = default)
    {
        var expectsDirectory = link is DirectoryInfo;
        for (var hops = 0; hops < MaximumLinkHops; hops++)
        {
            if (link.LinkTarget is not { } rawTarget || HasAmbiguousParentTraversal(repository, link.FullName, rawTarget, token)
                || link.ResolveLinkTarget(returnFinalTarget: false) is not { } target
                || PlainWorktreeRelativePath(repository, target.FullName, token) is not { } relative)
                return null;

            if (target.LinkTarget is null)
            {
                if (!(expectsDirectory ? Directory.Exists(target.FullName) : File.Exists(target.FullName)))
                    return null;

                return JoinNativeRelativePath(repository, relative);
            }

            link = target;
        }

        return null;
    }

    private static bool HasAmbiguousParentTraversal(string repository, string link, string target, CancellationToken token)
    {
        // The filesystem can follow a link before processing a later ".." in its path.
        var rootLength = Path.GetPathRoot(target.AsSpan()).Length;
        var current = rootLength == 0 ? Path.GetDirectoryName(link) ?? link : target[..rootLength];
        var newDepth = 0;
        foreach (var component in target[rootLength..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (component == "..")
            {
                if (newDepth > 0)
                {
                    if (PlainWorktreeRelativePath(repository, current, token) is null
                        || (File.GetAttributes(current) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        return true;
                    newDepth--;
                }

                current = Path.GetDirectoryName(current) ?? current;
            }
            else if (component != ".")
            {
                current = JoinNativeRelativePath(current, component);
                newDepth++;
            }
        }

        return false;
    }

    private static string? PlainWorktreeRelativePath(string repository, string path, CancellationToken token)
    {
        var relative = WorktreeRelativePath(repository, path, token);
        if (relative is null)
            return null;

        var parent = repository;
        foreach (var component in relative.Split(Path.DirectorySeparatorChar).SkipLast(1))
        {
            parent = JoinNativeRelativePath(parent, component);
            if (File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint))
                return null;
        }

        return relative;
    }

    private static bool VerifySameDirectory(string path, string reportedPath, CancellationToken token,
        Func<string, bool>? directoryExists = null, Func<string, IEnumerable<string>>? enumerateDirectories = null)
    {
        if (!string.Equals(path, reportedPath, StringComparison.OrdinalIgnoreCase) &&
            (GetSpellingKey(path) is not { } key ||
                !string.Equals(key, GetSpellingKey(reportedPath), StringComparison.OrdinalIgnoreCase)))
            return false;

        directoryExists ??= Directory.Exists;
        if (!directoryExists(path) || !directoryExists(reportedPath))
            return false;

        enumerateDirectories ??= Directory.EnumerateDirectories;
        // Check differing names against the reported ancestry so there is no need to enumerate an unverified directory.
        while (path != reportedPath)
        {
            if (Path.GetDirectoryName(path) is not { } parent || Path.GetDirectoryName(reportedPath) is not { } reportedParent)
                return OperatingSystem.IsWindows() && path.Length == 3 && reportedPath.Length == 3
                    && path[1] == Path.VolumeSeparatorChar && path.Equals(reportedPath, StringComparison.OrdinalIgnoreCase);

            var name = Path.GetFileName(reportedPath);
            if (Path.GetFileName(path) != name && !HasUniqueDirectoryEntry(reportedParent, name, enumerateDirectories, token))
                return false;

            path = parent;
            reportedPath = reportedParent;
        }

        return true;
    }

    private static bool HasUniqueDirectoryEntry(string parent, string name, Func<string, IEnumerable<string>> enumerateDirectories,
        CancellationToken token)
    {
        if (GetSpellingKey(name) is not { } key)
            return false;

        var matched = false;
        foreach (var directory in enumerateDirectories(parent))
        {
            token.ThrowIfCancellationRequested();
            if (!string.Equals(GetSpellingKey(Path.GetFileName(directory)), key, StringComparison.OrdinalIgnoreCase))
                continue;
            if (matched)
                return false;
            matched = true;
        }

        return matched;
    }

    private static string? GetSpellingKey(string path)
    {
        try
        {
            return path.Normalize();
        }
        catch (ArgumentException)
        {
            // Some filesystems accept names that .NET cannot normalize. They still support exact matching.
            return null;
        }
    }

    /// <summary>Matches generated directories by exact paths or filesystem-confirmed alternate spellings for one scan.</summary>
    /// <param name="paths">The absolute generated directory paths.</param>
    /// <param name="token">Cancels filesystem checks during the scan.</param>
    /// <param name="directoryExists">Optionally supplies the directory existence check.</param>
    /// <param name="enumerateDirectories">Optionally supplies the sibling directory enumeration.</param>
    internal sealed class GeneratedDirectoryPaths(IEnumerable<string> paths, CancellationToken token,
        Func<string, bool>? directoryExists = null, Func<string, IEnumerable<string>>? enumerateDirectories = null)
    {
        private readonly ILookup<string?, string> _paths = paths.ToLookup(path =>
        {
            token.ThrowIfCancellationRequested();
            return GetSpellingKey(path);
        }, StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Path, string ReportedPath), bool> _verifiedSpellings = [];

        /// <summary>Creates a matcher for Git-wholly-ignored build directories and the managed evidence scratch directory.</summary>
        internal GeneratedDirectoryPaths(string repository, IReadOnlySet<string>? ignoredBuildDirectories, CancellationToken token)
            : this(CreateGeneratedPaths(repository, ignoredBuildDirectories, token), token)
        {
        }

        private static IEnumerable<string> CreateGeneratedPaths(string repository,
            IReadOnlySet<string>? ignoredBuildDirectories, CancellationToken token)
        {
            var root = NormalizeRepositoryPath(repository);
            yield return PathUtils.PathUnder(root, LocalEvidenceDirectory, LocalEvidenceScratchName);

            if (ignoredBuildDirectories is null)
                yield break;

            foreach (var path in ignoredBuildDirectories)
            {
                token.ThrowIfCancellationRequested();
                // Git supplies slash-separated, worktree-relative paths. Path.Join preserves native filename spellings.
                yield return Path.GetFullPath(JoinNativeRelativePath(root, path));
            }
        }

        /// <summary>Checks whether the path identifies a generated directory on disk.</summary>
        internal bool Contains(string path)
        {
            token.ThrowIfCancellationRequested();
            if (_paths.Count == 0)
                return false;

            // A normalized key identifies candidates. Only the filesystem can confirm that their names are interchangeable.
            var key = GetSpellingKey(path);
            var candidates = _paths[key];
            return candidates.Contains(path, StringComparer.Ordinal)
                || (key is not null && candidates.Any(candidate => IsSameDirectory(path, candidate)));
        }

        /// <summary>Checks whether a file or directory path is generated or lies below a generated directory.</summary>
        /// <remarks>Alternate spellings match only after filesystem checks confirm the same directory identity.</remarks>
        internal bool ContainsDirectoryOrAncestor(string path)
        {
            token.ThrowIfCancellationRequested();
            if (_paths.Count == 0)
                return false;

            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            for (string? directory = fullPath; directory is not null; directory = Path.GetDirectoryName(directory))
            {
                if (Contains(directory))
                    return true;
            }

            return false;
        }

        private bool IsSameDirectory(string path, string reportedPath)
        {
            var spellings = (path, reportedPath);
            if (!_verifiedSpellings.TryGetValue(spellings, out var sameDirectory))
            {
                sameDirectory = VerifySameDirectory(path, reportedPath, token, directoryExists, enumerateDirectories);
                _verifiedSpellings.Add(spellings, sameDirectory);
            }

            return sameDirectory;
        }
    }
}
