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

    private const string LocalEvidenceScratchPath = LocalEvidenceDirectory + "/" + LocalEvidenceScratchName;
    /// <summary>Compares repository paths using Windows case folding and ordinal comparison elsewhere.</summary>
    internal static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Lists build directories Git ignores as a whole, leaving tracked and re-included inputs visible.</summary>
    internal static string[] GitIgnoredBuildDirectoriesArguments() =>
        ["-c", "core.fsmonitor=false", "status", "--porcelain=v1", "--ignored=matching", "--untracked-files=normal", "--no-renames", "-z", "--",
            ":(glob,icase)**/bin", ":(glob,icase)**/obj"];

    /// <summary>Collects the exact worktree-relative names of build directories Git reports as ignored.</summary>
    internal static IReadOnlySet<string> ParseIgnoredBuildDirectories(string status) =>
        status.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(entry => entry.StartsWith("!! ", StringComparison.Ordinal) && entry.EndsWith('/'))
            .Select(entry => entry[3..^1])
            .Where(path => Path.GetFileName(path).Equals("bin", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(path).Equals("obj", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Identifies a project candidate by its logical path and the path used to read it.</summary>
    internal readonly record struct Project(string LogicalPath, string ReadPath);

    private sealed record PendingDirectory(string LogicalPath, DirectoryInfo Directory, PendingDirectory? Parent, int Depth);

    /// <summary>Enumerates projects and templates reachable inside the worktree under their logical paths.</summary>
    /// <remarks>The default proof scan skips links it cannot resolve within the worktree, including directory cycles.</remarks>
    /// <param name="repository">The full worktree path.</param>
    /// <param name="ignoredBuildDirectories">Additional build directories that Git confirmed as ignored.</param>
    /// <param name="token">Cancels project discovery.</param>
    /// <param name="resolvePath">Optionally checks and resolves each candidate and descended directory before use.</param>
    /// <param name="budget">Optional checks for each entry before resolution and each directory before descent.</param>
    internal static IEnumerable<Project> EnumerateProjects(string repository, IReadOnlySet<string>? ignoredBuildDirectories, CancellationToken token = default,
        Func<string, FileSystemInfo, string>? resolvePath = null,
        (Action<string> CountEntry, Action<string, int> CheckDepth)? budget = null)
    {
        repository = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository));
        var ignoredPaths = new GeneratedDirectoryPaths(
            ignoredBuildDirectories?.Select(path => Path.GetFullPath(JoinNativeRelativePath(repository, path))) ?? [], token);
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
                    if (ShouldSkipDirectory(Path.GetRelativePath(repository, logicalPath)) || ignoredPaths.Contains(logicalPath))
                        continue;

                    var physicalPath = resolvePath is null
                        ? ResolveProofPath(repository, directory)
                        : resolvePath(logicalPath, directory);
                    if (physicalPath is null || (physicalPath != logicalPath && ignoredPaths.ContainsDirectoryOrAncestor(physicalPath)))
                        continue;
                    if (resolvePath is null && physicalPath != directory.FullName && IsAncestor(parent, physicalPath))
                        continue;

                    var depth = parent.Depth + 1;
                    budget?.CheckDepth(logicalPath, depth);
                    var next = physicalPath == directory.FullName ? directory : new DirectoryInfo(physicalPath);
                    pending.Push(new(logicalPath, next, parent, depth));
                    continue;
                }

                if (entry.Name.EndsWith(".csproj", PathComparison) || entry.Name.EndsWith(".csproj.template", PathComparison))
                {
                    var readPath = resolvePath is null ? ResolveProofPath(repository, entry) : resolvePath(logicalPath, entry);
                    if (readPath is not null)
                        yield return new(logicalPath, readPath);
                }
            }
        }
    }

    // These relative paths come from Git status, filesystem enumeration, or single link-target
    // components. Preserve native filenames, including whitespace-only Unix names, without rebasing.
    private static string JoinNativeRelativePath(string parent, string relativePath) => Path.Join(parent, relativePath);

    private static bool IsAncestor(PendingDirectory parent, string physicalPath)
    {
        for (PendingDirectory? ancestor = parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (string.Equals(ancestor.Directory.FullName, physicalPath, PathComparison))
                return true;
        }

        return false;
    }

    private static string? ResolveProofPath(string repository, FileSystemInfo entry)
    {
        if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return entry.FullName;

        try
        {
            return OperatingSystem.IsWindows() ? ResolveWorktreeLink(repository, entry) : ResolveUnixProofLink(repository, entry);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string? ResolveUnixProofLink(string repository, FileSystemInfo entry)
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
                if (WorktreeRelativePath(repository, target) is not { } relative)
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

    private static string? WorktreeRelativePath(string repository, string path)
    {
        repository = Path.TrimEndingDirectorySeparator(repository);
        if (path == repository)
            return string.Empty;

        var prefix = Path.EndsInDirectorySeparator(repository) ? repository : repository + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : null;
    }

    /// <summary>Resolves in-worktree link chains whose targets can be verified without lexical aliasing.</summary>
    internal static string? ResolveWorktreeLink(string repository, FileSystemInfo link)
    {
        for (var hops = 0; hops < MaximumLinkHops; hops++)
        {
            if (link.LinkTarget is not { } rawTarget || HasAmbiguousParentTraversal(repository, link.FullName, rawTarget)
                || link.ResolveLinkTarget(returnFinalTarget: false) is not { } target
                || !HasPlainWorktreeParents(repository, target.FullName))
                return null;

            if (target.LinkTarget is null)
                return target.FullName;

            link = target;
        }

        return null;
    }

    private static bool HasAmbiguousParentTraversal(string repository, string link, string target)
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
                    if (!HasPlainWorktreeParents(repository, current)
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

    private static bool HasPlainWorktreeParents(string repository, string path)
    {
        var relative = WorktreeRelativePath(repository, path);
        if (relative is null)
            return false;

        var parent = repository;
        foreach (var component in relative.Split(Path.DirectorySeparatorChar).SkipLast(1))
        {
            parent = JoinNativeRelativePath(parent, component);
            if (File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint))
                return false;
        }

        return true;
    }

    /// <summary>Matches generated directories by exact paths or filesystem-confirmed alternate spellings for one scan.</summary>
    /// <param name="paths">The absolute generated directory paths reported by Git.</param>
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
        private readonly Func<string, bool> _directoryExists = directoryExists ?? Directory.Exists;
        private readonly Func<string, IEnumerable<string>> _enumerateDirectories = enumerateDirectories ?? Directory.EnumerateDirectories;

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

        /// <summary>Checks whether a resolved directory is generated or lies below a generated directory.</summary>
        internal bool ContainsDirectoryOrAncestor(string path)
        {
            if (_paths.Count == 0)
                return false;

            for (string? directory = path; directory is not null; directory = Path.GetDirectoryName(directory))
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
                sameDirectory = VerifySameDirectory(path, reportedPath);
                _verifiedSpellings.Add(spellings, sameDirectory);
            }

            return sameDirectory;
        }

        private bool VerifySameDirectory(string path, string reportedPath)
        {
            if (!_directoryExists(path) || !_directoryExists(reportedPath))
                return false;

            // Both spellings must resolve, and each differing component must have only one matching
            // directory entry. Case and Unicode variants can coexist on filesystems that distinguish them.
            while (path != reportedPath)
            {
                if (Path.GetDirectoryName(path) is not { } parent || Path.GetDirectoryName(reportedPath) is not { } reportedParent)
                    return false;

                var name = Path.GetFileName(reportedPath);
                if (Path.GetFileName(path) != name && !HasUniqueDirectoryEntry(parent, name))
                    return false;

                path = parent;
                reportedPath = reportedParent;
            }

            return true;
        }

        private bool HasUniqueDirectoryEntry(string parent, string name)
        {
            // The reported path had a normalized lookup key, so its basename can be normalized directly.
            var key = name.Normalize();
            var matched = false;
            foreach (var directory in _enumerateDirectories(parent))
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
    }

    /// <summary>Whether to prune a built-in generated directory or Git metadata during package project discovery.</summary>
    /// <param name="relativePath">The logical directory path relative to the repository root.</param>
    internal static bool ShouldSkipDirectory(string relativePath)
    {
        var normalized = relativePath.Replace(Path.DirectorySeparatorChar, '/');
        return Path.GetFileName(relativePath) is "bin" or "obj" or ".git"
            || string.Equals(normalized, LocalEvidenceScratchPath, PathComparison);
    }
}
