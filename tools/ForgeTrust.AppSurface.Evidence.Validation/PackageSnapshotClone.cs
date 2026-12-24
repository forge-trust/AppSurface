using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Core;
using Microsoft.Win32.SafeHandles;
using static ForgeTrust.AppSurface.Evidence.Coverage.CoverageFileSystemInterop;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Stages an APFS package snapshot under a private root and publishes it without replacing any path.</summary>
[SupportedOSPlatform("macos")]
internal static class PackageSnapshotClone
{
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const uint CloneNoFollow = 0x0001 | 0x0008; // CLONE_NOFOLLOW | CLONE_NOFOLLOW_ANY
    private const uint RenameExclusive = 0x0004 | 0x0010; // RENAME_EXCL | RENAME_NOFOLLOW_ANY

    /// <summary>Clones regular files only. A failed check or a concurrent winner leaves the destination intact.</summary>
    /// <param name="source">An existing public package extraction or a previously verified snapshot.</param>
    /// <param name="destination">The absent final version or digest directory.</param>
    /// <param name="store">Private staging parent on the same APFS volume.</param>
    /// <param name="expected">Trusted tree digest from the embedded catalog.</param>
    /// <param name="validate">Checks source metadata and the current checkout lock on the complete staged copy.</param>
    /// <param name="token">Cancellation before publication discards only this operation's staging directory.</param>
    /// <returns>True only if this caller published the verified directory.</returns>
    internal static bool TryCreate(string source, string destination, string store, string expected,
        Func<string, bool> validate, CancellationToken token)
    {
        RequirePlainAncestors(store);
        RequirePlainAncestors(destination);
        Directory.CreateDirectory(store, PrivateDirectory);
        RequireOwned(store, directory: true);
        if (File.GetUnixFileMode(store) != PrivateDirectory) return false;

        var stage = PathUtils.PathUnder(store, ".stage-" + Guid.NewGuid().ToString("N"));
        if (MakeDirectory(stage, (uint)PrivateDirectory) != 0) return false;
        var published = false;
        try
        {
            var remaining = 4096;
            var bytes = 1L << 30;
            Clone(source, stage, 0, ref remaining, ref bytes, token);
            if (Digest(stage, token) != expected || !validate(stage)) return false;

            var parent = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(parent, PrivateDirectory);
            RequireOwned(parent, directory: true);
            token.ThrowIfCancellationRequested();
            published = Rename(stage, destination, RenameExclusive) == 0;
            return published;
        }
        finally
        {
            if (!published) Directory.Delete(stage, recursive: true);
        }
    }

    private static void Clone(string source, string stage, int depth, ref int remaining, ref long bytes,
        CancellationToken token)
    {
        if (depth > 32) throw new InvalidDataException("Package directory depth exceeded.");
        RequireOwned(source, directory: true);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (--remaining < 0 || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Excessive or linked package entries.");

            var target = PathUtils.PathUnder(stage, entry.Name);
            if (entry is DirectoryInfo)
            {
                Directory.CreateDirectory(target, PrivateDirectory);
                Clone(entry.FullName, target, depth + 1, ref remaining, ref bytes, token);
            }
            else
            {
                RequireOwned(entry.FullName, directory: false);
                bytes -= ((FileInfo)entry).Length;
                if (bytes < 0 || CloneFile(entry.FullName, target, CloneNoFollow) != 0)
                    throw new IOException("Package snapshot unavailable.");
            }
        }
    }

    /// <summary>Hashes each ordinal relative path, decimal Unix mode and binary SHA-256 of its contents.</summary>
    /// <param name="stage">Private, bounded, freshly cloned tree. No source paths are trusted during recheck.</param>
    /// <param name="token">Cancellation between files.</param>
    /// <returns>Uppercase SHA-256 of the framed inventory, including NuGet sidecars and archives.</returns>
    internal static string Digest(string stage, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            using var input = LocalEvidenceInputFile.Open(file, out _);
            var relative = Path.GetRelativePath(stage, file);
            var mode = (int)File.GetUnixFileMode(input.SafeFileHandle);
            hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{relative}\0{mode}\0")));
            hash.AppendData(SHA256.HashData(input));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void RequirePlainAncestors(string path)
    {
        // Inspect existing ancestors first. The final parent may itself be absent on first use.
        if (Path.GetDirectoryName(path) is { } parent) RequirePlainAncestors(parent);
        if (new DirectoryInfo(path).LinkTarget is not null)
            throw new IOException("Linked package cache path.");
    }

    private static void RequireOwned(string path, bool directory)
    {
        // Darwin O_CLOEXEC, O_NONBLOCK and O_NOFOLLOW_ANY avoid descriptor leaks, pipes and linked ancestors.
        var descriptor = UnixOpen(path, 0x01000000 | 0x0004 | 0x20000000);
        if (descriptor < 0) throw new IOException("Cannot safely open the package cache entry.");
        using var handle = new SafeFileHandle((nint)descriptor, ownsHandle: true);
        var buffer = Marshal.AllocHGlobal(UnixStatBufferSize);
        try
        {
            // Darwin stat64 on arm64 and x64 has st_mode, st_nlink and st_uid at offsets 4, 6 and 16.
            if (UnixFStat(descriptor, buffer) != 0 || unchecked((uint)Marshal.ReadInt32(buffer, 16)) != EffectiveUser())
                throw new IOException("Cannot verify package cache ownership.");
            var mode = ReadUnixMode(buffer, true, RuntimeInformation.ProcessArchitecture);
            if ((mode & 0xF000) != (directory ? 0x4000 : 0x8000) ||
                (mode & (uint)(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0 ||
                (!directory && Marshal.ReadInt16(buffer, 6) != 1))
                throw new IOException("Unsafe package cache entry.");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUser();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "mkdir")]
    private static extern int MakeDirectory(string path, uint mode);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "clonefile")]
    private static extern int CloneFile(string source, string destination, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "renamex_np")]
    private static extern int Rename(string source, string destination, uint flags);
}
