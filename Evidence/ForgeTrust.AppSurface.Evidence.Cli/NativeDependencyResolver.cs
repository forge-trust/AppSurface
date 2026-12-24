using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>Validates the native ELF dependency closure for the pinned Linux ARM64 pilot image.</summary>
/// <remarks>
/// The caller supplies an immutable host output directory and a matching read-only container mount.
/// The shell callback must run in the pinned, unprivileged, networkless SDK image with the controller's
/// fixed environment, including no loader overrides. It must reject failed or truncated output.
/// Only trusted image tools run. ELF files are read as data and are never executed.
/// The digest binds the image loader facts, cache, file bytes, and resolved edges.
/// A symbolic PIE apphost must match the pinned SDK template byte for byte. It may only be an
/// executable root, and all of its native dependencies still go through the ordinary loader checks.
/// </remarks>
internal static class NativeDependencyResolver
{
    private const int MaxFiles = 8192;
    private const int MaxElfFiles = 512;
    private const int MaxElfBytes = 32 * 1024 * 1024;
    private const long MaxTotalBytes = 512L * 1024 * 1024;
    private const int MaxEdges = 8192;
    private const int ChunkBytes = 1024 * 1024;
    private const string Loader = "/lib/ld-linux-aarch64.so.1";
    private static readonly string[] SystemDirectories =
        ["/lib/aarch64-linux-gnu", "/usr/lib/aarch64-linux-gnu", "/lib", "/usr/lib"];
    private static readonly Regex NamePattern = new(@"\A[A-Za-z0-9_+.-]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex CacheEntry = new(
        @"^\s*([A-Za-z0-9_+.-]+) \(libc6,AArch64\) => (/[^\s]+)$", RegexOptions.CultureInvariant);

    // These scripts are constants. All paths and offsets are separate shell arguments.
    private const string FactsScript = """
        set -eu
        if [ -e /etc/ld.so.preload ] || [ -L /etc/ld.so.preload ]; then exit 1; fi
        diagnostics=$(/lib/ld-linux-aarch64.so.1 --list-diagnostics)
        printf '%s\n' FACTS
        printf '%s\n' "$diagnostics" | while IFS= read -r line; do
          case "$line" in
            dl_hwcaps_subdirs=*|dl_hwcaps_subdirs_active=*|dl_platform=*|dl_dst_lib=*|path.system_dirs*|path.rtld=*|version.version=*) printf '%s\n' "$line";;
          esac
        done
        sha256sum /etc/ld.so.cache
        printf '%s\n' CACHE
        /sbin/ldconfig -p
        """;

    private const string ProbeScript = """
        set -eu
        for file do
          if [ -e "$file" ] || [ -L "$file" ]; then
            [ -f "$file" ] || exit 1
            resolved=$(readlink -f -- "$file")
            size=$(stat -L -c %s -- "$file")
            printf 'F\t%s\t%s\n' "$resolved" "$size"
          else
            printf 'M\n'
          fi
        done
        """;

    private const string DirectoryScript = """
        set -eu
        for dir do
          for suffix in glibc-hwcaps tls aarch64; do
            if [ -e "$dir/$suffix" ] || [ -L "$dir/$suffix" ]; then exit 1; fi
          done
        done
        printf 'ok\n'
        """;

    private const string ReadScript = """
        set -eu
        dd if="$1" bs=1048576 skip="$2" count=1 status=none | base64 -w 0
        """;

    // Resolve the template independently of the sealed output. Ambiguous SDK installations fail closed.
    private const string AppHostDigestScript = """
        set -eu
        set -- /usr/share/dotnet/sdk/*/AppHostTemplate/apphost
        [ "$#" -eq 1 ] && [ -f "$1" ] && [ "$(readlink -f -- "$1")" = "$1" ] || exit 1
        digest=$(sha256sum -- "$1")
        printf '%s' "${digest%% *}"
        """;

    /// <summary>Returns a deterministic lowercase SHA-256 of the validated native closure.</summary>
    /// <param name="targetDirectory">Host directory containing the sealed Release output.</param>
    /// <param name="containerTargetDirectory">Absolute container path of the same output.</param>
    /// <param name="runShell">Runs the supplied arguments for <c>/bin/sh</c> in the pinned container.</param>
    /// <param name="cancellationToken">Cancels reads and validation.</param>
    /// <returns>A digest of the loader facts, resolved file identities and dependency edges.</returns>
    /// <exception cref="InvalidDataException">The image, ELF, search path or dependency is unsupported or ambiguous.</exception>
    internal static async Task<string> ValidateAsync(
        string targetDirectory,
        string containerTargetDirectory,
        Func<IReadOnlyList<string>, CancellationToken, Task<string>> runShell,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runShell);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory)
            || !IsContainerTarget(containerTargetDirectory))
        {
            throw Invalid("Invalid sealed output directory.");
        }

        try
        {
            var validation = new Validation(Path.GetFullPath(targetDirectory), containerTargetDirectory, runShell, cancellationToken);
            return await validation.RunAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException or ArgumentException or OverflowException or FormatException)
        {
            throw new InvalidDataException("Native dependency validation failed.", exception);
        }
    }

    private static bool IsContainerTarget(string? path) =>
        path is { Length: > 0 and <= 4096 }
        && path.StartsWith("/src/", StringComparison.Ordinal)
        && Regex.IsMatch(path, @"/bin/Release/net[1-9][0-9]?\.[0-9]\z", RegexOptions.CultureInvariant)
        && path[1..].Split('/').All(IsName);

    private static bool IsName(string name) =>
        name.Length is > 0 and <= 255 && name is not "." and not ".." && NamePattern.IsMatch(name);

    private static InvalidDataException Invalid(string reason) => new(reason);

    private sealed record Elf(string[] Needed, string? Soname, string? Rpath, string? Runpath, bool Executable,
        bool RequiresAppHostMatch);

    private sealed record NativeFile(string Path, string Digest, Elf Elf);

    private sealed record Probe(string Path, int Size);

    private sealed class Validation(
        string hostRoot,
        string containerRoot,
        Func<IReadOnlyList<string>, CancellationToken, Task<string>> shell,
        CancellationToken token)
    {
        private readonly Dictionary<string, NativeFile> _files = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Probe?> _probes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _cache = new(StringComparer.Ordinal);
        private readonly HashSet<string> _checkedDirectories = new(StringComparer.Ordinal);
        private readonly SortedSet<string> _bindings = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _resolvedNames = new(StringComparer.Ordinal);
        private readonly HashSet<string> _contexts = new(StringComparer.Ordinal);
        private string? _appHostDigest;
        private long _totalBytes;
        private int _edges;

        internal async Task<string> RunAsync()
        {
            var facts = await CallAsync(FactsScript).ConfigureAwait(false);
            ReadFacts(facts);
            _bindings.Add("facts:" + Hash(Encoding.UTF8.GetBytes(facts)));
            await CheckDirectoriesAsync(SystemDirectories).ConfigureAwait(false);
            var loader = await ReadImageFileAsync(Loader).ConfigureAwait(false);
            if (loader is null)
            {
                throw Invalid("Pinned loader is missing.");
            }

            await ReadHostFilesAsync().ConfigureAwait(false);
            var roots = _files.Values.Where(file => IsTargetPath(file.Path)).ToArray();
            var referenced = roots.SelectMany(file => file.Elf.Needed).ToHashSet(StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (var root in roots.Where(file => file.Elf.Executable || !referenced.Contains(FileName(file.Path)))
                         .OrderBy(file => file.Path, StringComparer.Ordinal))
            {
                await VisitAsync(root, [], visited, new HashSet<string>(StringComparer.Ordinal)).ConfigureAwait(false);
            }

            // Disconnected cycles have no unreferenced root.
            foreach (var root in roots.OrderBy(file => file.Path, StringComparer.Ordinal).Where(file => !visited.Contains(file.Path)))
            {
                await VisitAsync(root, [], visited, new HashSet<string>(StringComparer.Ordinal)).ConfigureAwait(false);
            }

            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var bytes in _bindings.Select(Encoding.UTF8.GetBytes))
            {
                var length = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
                digest.AppendData(length);
                digest.AppendData(bytes);
            }

            return Convert.ToHexStringLower(digest.GetHashAndReset());
        }

        private async Task<string> CallAsync(string script, params string[] arguments)
        {
            token.ThrowIfCancellationRequested();
            var result = await shell(["-c", script, "sh", .. arguments], token).ConfigureAwait(false);
            if (result is null || result.Length > 8 * 1024 * 1024)
            {
                throw Invalid("Invalid image inspection output.");
            }

            return result;
        }

        private void ReadFacts(string facts)
        {
            var lines = facts.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            string[] expected =
            [
                "dl_hwcaps_subdirs=\"\"", "dl_hwcaps_subdirs_active=0x0", "dl_platform=\"aarch64\"",
                "dl_dst_lib=\"lib/aarch64-linux-gnu\"", "path.rtld=\"/lib/ld-linux-aarch64.so.1\"",
                "path.system_dirs[0x0]=\"/lib/aarch64-linux-gnu/\"",
                "path.system_dirs[0x1]=\"/usr/lib/aarch64-linux-gnu/\"",
                "path.system_dirs[0x2]=\"/lib/\"", "path.system_dirs[0x3]=\"/usr/lib/\"",
                "version.version=\"2.39\""
            ];
            var cacheIndex = Array.IndexOf(lines, "CACHE");
            if (lines.Length < expected.Length + 4 || lines[0] != "FACTS" || cacheIndex != expected.Length + 2
                || !lines.Skip(1).Take(expected.Length).ToHashSet(StringComparer.Ordinal).SetEquals(expected)
                || !Regex.IsMatch(lines[expected.Length + 1], @"\A[0-9a-f]{64}  /etc/ld\.so\.cache\z"))
            {
                throw Invalid("Unsupported pinned loader facts or hardware capabilities.");
            }

            var header = Regex.Match(lines[cacheIndex + 1], @"\A([0-9]+) libs found in cache `/etc/ld\.so\.cache'\z");
            if (!header.Success || !int.TryParse(header.Groups[1].Value, out var count)
                || count > 1024 || lines.Length != cacheIndex + count + 3
                || !lines[^1].StartsWith("Cache generated by: ldconfig ", StringComparison.Ordinal))
            {
                throw Invalid("Invalid image loader cache.");
            }

            foreach (var match in lines.Skip(cacheIndex + 2).Take(count).Select(static line => CacheEntry.Match(line)))
            {
                if (!match.Success || !IsName(match.Groups[1].Value) || !IsSystemFile(match.Groups[2].Value))
                {
                    throw Invalid("Unsupported image loader cache entry.");
                }

                var name = match.Groups[1].Value;
                if (!_cache.TryGetValue(name, out var paths))
                {
                    _cache.Add(name, paths = []);
                }

                paths.Add(match.Groups[2].Value);
            }
        }

        private async Task ReadHostFilesAsync()
        {
            var pending = new Stack<string>();
            pending.Push(hostRoot);
            var count = 0;
            while (pending.TryPop(out var directory))
            {
                token.ThrowIfCancellationRequested();
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                {
                    throw Invalid("Linked output directories are unsupported.");
                }

                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++count > MaxFiles)
                    {
                        throw Invalid("Output inventory exceeds the native validation limit.");
                    }

                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        throw Invalid("Linked output entries are unsupported.");
                    }

                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push(entry);
                        continue;
                    }

                    var relative = Path.GetRelativePath(hostRoot, entry).Replace(Path.DirectorySeparatorChar, '/');
                    if (!relative.Split('/').All(IsName))
                    {
                        throw Invalid("Unsupported output filename.");
                    }

                    var path = ProtectedTestSandbox.ContainerPath(containerRoot, relative);
                    using var stream = File.OpenRead(entry);
                    var magic = new byte[4];
                    var read = stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false);
                    var isElf = read == 4 && magic.AsSpan().SequenceEqual(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' });
                    if (!isElf)
                    {
                        if (IsLibraryPath(path))
                        {
                            throw Invalid("Native library is not an ELF file.");
                        }

                        continue;
                    }

                    var size = CheckSize(stream.Length);
                    var bytes = new byte[size];
                    stream.Position = 0;
                    stream.ReadExactly(bytes);
                    await AddFileAsync(path, bytes).ConfigureAwait(false);
                }
            }
        }

        private int CheckSize(long size)
        {
            if (size <= 0 || size > MaxElfBytes || (_totalBytes += size) > MaxTotalBytes)
            {
                throw Invalid("Native file size exceeds the validation limit.");
            }

            return (int)size;
        }

        private async Task<NativeFile> AddFileAsync(string path, byte[] bytes)
        {
            if (_files.Count >= MaxElfFiles)
            {
                throw Invalid("Native file count exceeds the validation limit.");
            }

            var file = new NativeFile(path, Hash(bytes), ParseElf(bytes));
            if (file.Elf.RequiresAppHostMatch)
            {
                if (!IsTargetPath(path) || IsLibraryPath(path))
                {
                    throw Invalid("A symbolic apphost cannot be a native library or image dependency.");
                }

                _appHostDigest ??= await CallAsync(AppHostDigestScript).ConfigureAwait(false);
                if (file.Digest != _appHostDigest)
                {
                    throw Invalid("Native executable does not match the pinned SDK apphost template.");
                }
            }

            _files.Add(path, file);
            _bindings.Add("file:" + path + ":" + file.Digest);
            return file;
        }

        private async Task<NativeFile?> ReadImageFileAsync(string path)
        {
            if (_files.TryGetValue(path, out var existing))
            {
                return existing;
            }

            var probe = await ProbeAsync([path]).ConfigureAwait(false);
            if (probe[0] is not { } found)
            {
                return null;
            }

            if (_files.TryGetValue(found.Path, out existing))
            {
                return existing;
            }

            var size = CheckSize(found.Size);
            var bytes = new byte[size];
            for (var offset = 0; offset < size; offset += ChunkBytes)
            {
                var output = await CallAsync(ReadScript, found.Path, (offset / ChunkBytes).ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);
                var chunk = Convert.FromBase64String(output);
                if (chunk.Length != Math.Min(ChunkBytes, size - offset))
                {
                    throw Invalid($"Incomplete image file read at offset {offset}: expected {Math.Min(ChunkBytes, size - offset)} bytes, received {chunk.Length}.");
                }

                chunk.CopyTo(bytes, offset);
            }

            return await AddFileAsync(found.Path, bytes).ConfigureAwait(false);
        }

        private async Task<Probe?[]> ProbeAsync(string[] paths)
        {
            var missing = paths.Where(path => !_probes.ContainsKey(path)).Distinct(StringComparer.Ordinal).ToArray();
            if (missing.Length > 0)
            {
                if (missing.Any(path => !IsSystemFile(path)))
                {
                    throw Invalid("Image lookup outside the pinned library directories.");
                }

                var result = (await CallAsync(ProbeScript, missing).ConfigureAwait(false)).Split('\n');
                if (result.Length != missing.Length + 1 || result[^1] != "")
                {
                    throw Invalid("Incomplete image path inspection.");
                }

                for (var i = 0; i < missing.Length; i++)
                {
                    var fields = result[i].Split('\t');
                    if (fields is ["M"])
                    {
                        _probes.Add(missing[i], null);
                    }
                    else if (fields is ["F", var resolved, var size] && IsSystemFile(resolved)
                             && resolved.StartsWith("/usr/lib/", StringComparison.Ordinal)
                             && int.TryParse(size, out var length) && length > 0 && length <= MaxElfBytes)
                    {
                        _probes.Add(missing[i], new Probe(resolved, length));
                    }
                    else
                    {
                        throw Invalid("Unsupported image file or symbolic link.");
                    }
                }
            }

            return paths.Select(path => _probes[path]).ToArray();
        }

        private async Task CheckDirectoriesAsync(IEnumerable<string> directories)
        {
            var uncheckedDirs = directories.Distinct(StringComparer.Ordinal).Where(dir => !_checkedDirectories.Contains(dir)).ToArray();
            var imageDirs = new List<string>();
            foreach (var dir in uncheckedDirs)
            {
                if (SystemDirectories.Contains(dir, StringComparer.Ordinal))
                {
                    imageDirs.Add(dir);
                }
                else if (IsTargetPath(dir))
                {
                    var host = HostPath(dir);
                    if (!Directory.Exists(host))
                    {
                        throw Invalid("Native search directory does not exist in the sealed output.");
                    }

                    foreach (var child in new[] { "glibc-hwcaps", "tls", "aarch64" }
                                 .Select(suffix => PathUtils.PathUnder(host, suffix)))
                    {
                        if (File.Exists(child) || Directory.Exists(child) || new FileInfo(child).LinkTarget is not null)
                        {
                            throw Invalid("Unmodeled native hardware-capability search directory.");
                        }
                    }
                }
                else
                {
                    throw Invalid("Native search directory is outside sealed roots.");
                }
            }

            if (imageDirs.Count > 0 && (await CallAsync(DirectoryScript, imageDirs.ToArray()).ConfigureAwait(false)).TrimEnd('\n') != "ok")
            {
                throw Invalid("Unsupported image hardware-capability search directory.");
            }

            _checkedDirectories.UnionWith(uncheckedDirs);
        }

        private bool IsTargetPath(string path) =>
            path == containerRoot || path.StartsWith(containerRoot + "/", StringComparison.Ordinal);

        private string HostPath(string path) => path == containerRoot
            ? hostRoot
            : PathUtils.PathUnder(hostRoot, path[(containerRoot.Length + 1)..]);

        private async Task VisitAsync(NativeFile file, string[] inherited, HashSet<string> visited, HashSet<string> stack)
        {
            token.ThrowIfCancellationRequested();
            if (stack.Count >= 128)
            {
                throw Invalid("Native dependency depth exceeds the validation limit.");
            }

            if (!stack.Add(file.Path))
            {
                return;
            }

            visited.Add(file.Path);
            var context = file.Path + "|" + string.Join('|', inherited);
            if (!_contexts.Add(context))
            {
                stack.Remove(file.Path);
                return;
            }

            if (_contexts.Count > MaxEdges)
            {
                throw Invalid("Native dependency contexts exceed the validation limit.");
            }

            if (file.Elf.Soname is { } soname)
            {
                BindName(soname, file.Path);
            }

            var rpath = ExpandPaths(file.Elf.Rpath, file.Path);
            var runpath = ExpandPaths(file.Elf.Runpath, file.Path);
            // glibc ignores DT_RPATH when DT_RUNPATH is present on the same object.
            var effectiveRpath = file.Elf.Runpath is null ? rpath : [];
            var descendants = effectiveRpath.Concat(inherited).Distinct(StringComparer.Ordinal).ToArray();
            var search = file.Elf.Runpath is null ? descendants : runpath;
            await CheckDirectoriesAsync(search).ConfigureAwait(false);
            foreach (var name in file.Elf.Needed)
            {
                if (++_edges > MaxEdges)
                {
                    throw Invalid("Native dependency graph exceeds the validation limit.");
                }

                var candidates = new List<string>();
                var imageCandidates = new List<string>();
                foreach (var dir in search.Concat(SystemDirectories).Distinct(StringComparer.Ordinal))
                {
                    var candidate = ProtectedTestSandbox.ContainerPath(dir, name);
                    if (IsTargetPath(dir))
                    {
                        var host = HostPath(candidate);
                        if (File.Exists(host) || Directory.Exists(host) || new FileInfo(host).LinkTarget is not null)
                        {
                            if (!_files.ContainsKey(candidate))
                            {
                                throw Invalid("Native dependency is not a validated ELF file.");
                            }

                            candidates.Add(candidate);
                        }
                    }
                    else
                    {
                        imageCandidates.Add(candidate);
                    }
                }

                if (_cache.TryGetValue(name, out var cached))
                {
                    imageCandidates.AddRange(cached);
                }

                var probes = await ProbeAsync(imageCandidates.Distinct(StringComparer.Ordinal).ToArray()).ConfigureAwait(false);
                candidates.AddRange(probes.OfType<Probe>().Select(probe => probe.Path));
                var unique = candidates.Distinct(StringComparer.Ordinal).ToArray();
                if (unique.Length != 1)
                {
                    throw Invalid("Native dependency is missing or ambiguous.");
                }

                var resolved = unique[0];
                BindName(name, resolved);
                var child = _files.GetValueOrDefault(resolved)
                    ?? await ReadImageFileAsync(resolved).ConfigureAwait(false)
                    ?? throw Invalid("Native dependency disappeared.");
                if (child.Elf.RequiresAppHostMatch)
                {
                    throw Invalid("An SDK apphost cannot satisfy a native dependency.");
                }

                _bindings.Add("edge:" + file.Path + ":" + name + ":" + child.Path);
                await VisitAsync(child, descendants, visited, stack).ConfigureAwait(false);
            }

            stack.Remove(file.Path);
        }

        private void BindName(string name, string path)
        {
            if (_resolvedNames.TryGetValue(name, out var previous) && previous != path)
            {
                throw Invalid("Native dependency resolves differently across the closure.");
            }

            _resolvedNames[name] = path;
        }

        private string[] ExpandPaths(string? value, string declaringFile)
        {
            if (value is null)
            {
                return [];
            }

            var origin = declaringFile[..declaringFile.LastIndexOf('/')];
            var paths = new List<string>();
            foreach (var raw in value.Split(':'))
            {
                string expanded;
                if (raw == "$ORIGIN" || raw.StartsWith("$ORIGIN/", StringComparison.Ordinal))
                {
                    expanded = origin + raw[7..];
                }
                else if (raw == "${ORIGIN}" || raw.StartsWith("${ORIGIN}/", StringComparison.Ordinal))
                {
                    expanded = origin + raw[9..];
                }
                else if (raw.StartsWith('/'))
                {
                    expanded = raw;
                }
                else
                {
                    throw Invalid("Unsupported native search path.");
                }

                var segments = new List<string>();
                foreach (var segment in expanded[1..].Split('/'))
                {
                    if (segment == "..")
                    {
                        if (segments.Count == 0)
                        {
                            throw Invalid("Native search path escapes its root.");
                        }

                        segments.RemoveAt(segments.Count - 1);
                    }
                    else if (segment != ".")
                    {
                        if (!IsName(segment))
                        {
                            throw Invalid("Unsupported native search path component.");
                        }

                        segments.Add(segment);
                    }
                }

                var normalized = "/" + string.Join('/', segments);
                // A path that exits and re-enters a root can traverse a symlink before normalization.
                // Reject parent traversal in absolute paths and permit it only within the origin's root.
                var root = IsTargetPath(origin) ? containerRoot : null;
                if ((raw.StartsWith('/') && raw.Split('/').Contains(".."))
                    || (root is null && raw.Split('/').Contains(".."))
                    || (root is not null && !IsTargetPath(normalized))
                    || (!IsTargetPath(normalized) && !SystemDirectories.Contains(normalized, StringComparer.Ordinal)))
                {
                    throw Invalid("Native search path is outside sealed roots.");
                }

                if (root is not null && (raw.StartsWith("$ORIGIN", StringComparison.Ordinal)
                                         || raw.StartsWith("${ORIGIN}", StringComparison.Ordinal)))
                {
                    var depth = origin.Length == root.Length ? 0 : origin[(root.Length + 1)..].Split('/').Length;
                    var suffix = raw.StartsWith("$ORIGIN", StringComparison.Ordinal) ? raw[7..] : raw[9..];
                    var descended = false;
                    foreach (var segment in suffix.Split('/', StringSplitOptions.RemoveEmptyEntries))
                    {
                        // Cancelling a named component could traverse a missing directory before normalization.
                        if (segment == ".." && (descended || --depth < 0))
                        {
                            throw Invalid("Native search path escapes the sealed output.");
                        }

                        if (segment != ".." && segment != ".")
                        {
                            depth++;
                            descended = true;
                        }
                    }
                }

                paths.Add(normalized);
            }

            return paths.ToArray();
        }
    }

    private static bool IsSystemFile(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash > 0 && SystemDirectories.Contains(path[..slash], StringComparer.Ordinal) && IsName(path[(slash + 1)..]);
    }

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static bool IsLibraryPath(string path) =>
        Regex.IsMatch(FileName(path), @"\.so(?:\.[0-9]+)*\z", RegexOptions.CultureInvariant);

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static Elf ParseElf(byte[] bytes)
    {
        static void Require(bool condition)
        {
            if (!condition)
            {
                throw Invalid("Unsupported or malformed ARM64 ELF.");
            }
        }

        ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));
        uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
        ulong U64(int offset) => BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset, 8));
        int Offset(ulong offset, ulong length)
        {
            Require(offset <= (ulong)bytes.Length && length <= (ulong)bytes.Length - offset);
            return (int)offset;
        }

        string CString(int offset, int limit)
        {
            var end = Array.IndexOf(bytes, (byte)0, offset, limit);
            Require(end >= offset && end - offset <= 4096);
            var span = bytes.AsSpan(offset, end - offset);
            foreach (var b in span)
            {
                Require(b is >= 0x20 and <= 0x7e);
            }

            return Encoding.ASCII.GetString(span);
        }

        Require(bytes.Length >= 64 && bytes[0] == 0x7f && bytes[1] == 'E' && bytes[2] == 'L' && bytes[3] == 'F'
            && bytes[4] == 2 && bytes[5] == 1 && bytes[6] == 1 && bytes[7] is 0 or 3
            && U16(16) is 2 or 3 && U16(18) == 183 && U32(20) == 1 && U16(52) == 64 && U16(54) == 56);
        var phCount = U16(56);
        Require(phCount is > 0 and <= 128);
        var ph = Offset(U64(32), (ulong)phCount * 56);
        var loads = new List<(ulong Address, ulong Offset, ulong Size)>();
        (int Offset, int Size, ulong Address)? dynamic = null;
        var executable = U16(16) == 2;
        var hasInterpreter = false;
        for (var i = 0; i < phCount; i++)
        {
            var header = ph + i * 56;
            var type = U32(header);
            var offset = U64(header + 8);
            var address = U64(header + 16);
            var size = U64(header + 32);
            if (type == 1)
            {
                Offset(offset, size);
                Require(size <= U64(header + 40));
                loads.Add((address, offset, size));
            }
            else if (type == 2)
            {
                Require(dynamic is null && size is > 0 and <= 65536 && size % 16 == 0);
                dynamic = (Offset(offset, size), (int)size, address);
            }
            else if (type == 3)
            {
                Require(!hasInterpreter && size == (ulong)Loader.Length + 1);
                var start = Offset(offset, size);
                Require(CString(start, (int)size) == Loader);
                hasInterpreter = true;
                executable = true;
            }
        }

        Require(dynamic is not null && loads.Count > 0);

        // Each file-backed range must map to exactly one load segment.
        int MappedOffset(ulong address, ulong size)
        {
            var mappings = loads.Where(load => address >= load.Address
                && address - load.Address <= load.Size
                && size <= load.Size - (address - load.Address)).ToArray();
            Require(mappings.Length == 1);
            var segment = mappings[0];
            return Offset(checked(segment.Offset + (address - segment.Address)), size);
        }

        // ELF dynamic tags that may occur only once in the supported loader profile.
        const ulong dtStrtab = 5;
        const ulong dtStrsz = 10;
        const ulong dtSoname = 14;
        const ulong dtRpath = 15;
        const ulong dtSymbolic = 16;
        const ulong dtTextrel = 22;
        const ulong dtRunpath = 29;
        const ulong dtFlags = 30;
        const ulong dtFlags1 = 0x6ffffffb;

        var needed = new List<ulong>();
        var single = new Dictionary<ulong, ulong>();
        var terminated = false;
        var dyn = dynamic!.Value;
        Require(MappedOffset(dyn.Address, (ulong)dyn.Size) == dyn.Offset);
        for (var pos = dyn.Offset; pos < dyn.Offset + dyn.Size; pos += 16)
        {
            var tag = U64(pos);
            var value = U64(pos + 8);
            if (tag == 0)
            {
                terminated = true;
                break;
            }

            // Loader extensions that can introduce alternate objects or change search rules are unsupported.
            Require(tag is not (0x7ffffffd or 0x7fffffff or 0x6ffffefa or 0x6ffffefb or 0x6ffffefc
                or 0x6ffffdfc or 0x6ffffdfd));
            if (tag == 1)
            {
                Require(needed.Count < 256);
                needed.Add(value);
            }
            else if (tag is dtStrtab or dtStrsz or dtSoname or dtRpath or dtSymbolic or dtTextrel
                or dtRunpath or dtFlags or dtFlags1)
            {
                Require(single.TryAdd(tag, value));
            }
        }

        Require(terminated && single.ContainsKey(dtStrtab) && single.ContainsKey(dtStrsz));
        // The legacy tags carry the same restrictions as their DT_FLAGS equivalents.
        // Their presence matters even when the value field is zero.
        const ulong dfSymbolic = 0x02;
        const ulong dfTextrel = 0x04;
        var flags = single.GetValueOrDefault(dtFlags);
        if (single.ContainsKey(dtSymbolic))
        {
            flags |= dfSymbolic;
        }

        if (single.ContainsKey(dtTextrel))
        {
            flags |= dfTextrel;
        }

        var flags1 = single.GetValueOrDefault(dtFlags1);
        // The SDK's PIE has DF_SYMBOLIC | DF_BIND_NOW and DF_1_PIE | DF_1_NOW. Its shape alone
        // grants no admission. AddFileAsync checks the entire file against the sealed SDK image.
        var requiresAppHostMatch = flags == 0x0a && flags1 == 0x08000001 && U16(16) == 3 && hasInterpreter
            && !single.ContainsKey(dtSoname) && !single.ContainsKey(dtRpath) && !single.ContainsKey(dtRunpath);
        if (!requiresAppHostMatch && ((flags & ~0x19UL) != 0 || (flags1 & ~0x08000089UL) != 0))
        {
            throw Invalid($"Unsupported ELF dynamic flags {flags:x}/{flags1:x}.");
        }
        var stringAddress = single[dtStrtab];
        var stringSize = single[dtStrsz];
        Require(stringSize is > 0 and <= 16 * 1024 * 1024);
        var table = MappedOffset(stringAddress, stringSize);
        string GetString(ulong index)
        {
            Require(index < stringSize);
            return CString(table + (int)index, (int)(stringSize - index));
        }

        var names = needed.Select(GetString).ToArray();
        Require(names.All(IsName) && names.Distinct(StringComparer.Ordinal).Count() == names.Length);
        string? soname = null;
        if (single.TryGetValue(dtSoname, out var sonameIndex))
        {
            soname = GetString(sonameIndex);
            Require(IsName(soname));
        }

        return new Elf(names, soname, single.TryGetValue(dtRpath, out var rpath) ? GetString(rpath) : null,
            single.TryGetValue(dtRunpath, out var runpath) ? GetString(runpath) : null, executable, requiresAppHostMatch);
    }
}
