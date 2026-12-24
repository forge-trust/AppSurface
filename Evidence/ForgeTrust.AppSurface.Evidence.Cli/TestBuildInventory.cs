using System.Security.Cryptography;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>A regular file in a controller-owned tree. Paths use the protected Linux spelling.</summary>
internal sealed record TestBuildFile(string Path, long Length, string Sha256);

/// <summary>
/// Captures complete, bounded file sets. Only the controller sees host paths. A directory is read only
/// after the phase owning it and all descendants have exited. Never scan through a linked directory.
/// </summary>
internal static class TestBuildInventory
{
    internal const int MaximumEntries = 100_000;
    internal const long MaximumBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>Rejects links, device files, pipes and multiply linked files before opening a tree for reading.</summary>
    internal static async Task CheckTreeAsync(string directory, IChildProcessRunner runner, CancellationToken token)
    {
        CheckAncestors(directory);
        var result = await runner.RunAsync(new ChildProcessRequest("/usr/bin/find",
            [".", "!", "-type", "d", "!", "(", "-type", "f", "-links", "1", ")", "-print"], directory), token).ConfigureAwait(false);
        if (!result.Started || result.ExitCode != 0 || result.OutputIncomplete || result.StandardOutput.Length != 0)
            throw new InvalidDataException("Inventory contains links or unsupported entries.");
    }

    /// <summary>Checks the leaf and every existing ancestor, including a dangling symbolic link.</summary>
    internal static void CheckAncestors(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
        {
            if (current.LinkTarget is not null || (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0))
                throw new InvalidDataException("Linked build path.");
        }
    }

    /// <summary>Rejects a shared root or ancestor relationship, including case aliases on a development host.</summary>
    internal static void RequireDisjoint(params string[] paths)
    {
        var roots = paths.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).ToArray();
        for (var i = 0; i < roots.Length; ++i)
        {
            CheckAncestors(roots[i]);
            for (var j = 0; j < i; ++j)
            {
                if (RootsOverlap(roots[i], roots[j]))
                    throw new InvalidDataException("Protected directories must be disjoint.");
            }
        }
    }

    /// <summary>Checks normalized host roots for equality or nesting, including case aliases on macOS.</summary>
    internal static bool RootsOverlap(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
        || left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Atomically claims a fresh private directory without adopting existing files or empty roots.</summary>
    internal static void Claim(string path)
    {
        CheckAncestors(path);
        var parent = Directory.GetParent(Path.GetFullPath(path)) ?? throw new InvalidDataException("Root is not a workspace.");
        if (OperatingSystem.IsWindows() || !parent.Exists)
            throw new InvalidDataException("A Unix controller with an existing parent directory is required.");

        var temporary = PathUtils.PathUnder(parent.FullName, ".prepare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            Directory.Move(temporary, path);
        }
        finally
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary);
        }
    }

    /// <summary>
    /// Inspects a clean checkout or sealed snapshot. The checkout excludes only its top-level Git metadata.
    /// For a snapshot, the declared output mounts have separate inventories.
    /// </summary>
    internal static async Task<TestBuildFile[]> CaptureAsync(
        string root, CancellationToken token, IReadOnlySet<string>? mounts = null, bool checkout = false)
    {
        CheckAncestors(root);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<TestBuildFile>();
        long bytes = 0;
        await VisitAsync(root, 0).ConfigureAwait(false);
        return files.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();

        async Task VisitAsync(string directory, int depth)
        {
            if (depth > 64)
                throw new InvalidDataException("Inventory nesting exceeded.");
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (checkout && depth == 0 && entry.Name == ".git")
                    continue;
                var relative = Path.GetRelativePath(root, entry.FullName);
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || entry.Name.Contains('\\')
                    || relative.Length > 1024 || entry.Name.Any(char.IsControl)
                    || !visited.Add(relative) || visited.Count > MaximumEntries)
                    throw new InvalidDataException("Inventory entry is ambiguous or over budget.");
                if (entry is DirectoryInfo)
                {
                    if (mounts?.Contains(relative) == true)
                        continue;
                    if ((checkout || mounts is not null) && entry.Name.ToLowerInvariant() is "bin" or "obj")
                        throw new InvalidDataException("Undeclared or pre-existing build directory.");
                    await VisitAsync(entry.FullName, depth + 1).ConfigureAwait(false);
                    continue;
                }

                var length = ((FileInfo)entry).Length;
                if (length > MaximumBytes - bytes)
                    throw new InvalidDataException("Inventory bytes exceeded.");
                bytes += length;
                await using var stream = File.OpenRead(entry.FullName);
                var hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
                if (stream.Position != length)
                    throw new InvalidDataException("File changed while reading.");
                files.Add(new TestBuildFile(relative, length, Convert.ToHexStringLower(hash)));
            }
        }
    }

    /// <summary>Copies only the inventoried files. All output mount points are created separately.</summary>
    internal static void Snapshot(string checkout, string source, IEnumerable<TestBuildFile> files, CancellationToken token)
    {
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var destination = PathUtils.PathUnder(source, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(PathUtils.PathUnder(checkout, file.Path), destination);
        }
    }

    /// <summary>Reads a controller file within the same strict byte limit used by Evidence input.</summary>
    internal static byte[] Read(string path, int maximum = EvidenceCanonicalJson.MaximumInputBytes)
    {
        CheckAncestors(path);
        using var stream = File.OpenRead(path);
        if (stream.Length is 0 || stream.Length > maximum)
            throw new InvalidDataException("Protected input size is invalid.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("Protected input changed.");
        return bytes;
    }
}
