using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AlpineRecovery;

/// <summary>One relative object in the v1 artifact inventory. Never interpret a downloaded name as a path.</summary>
internal sealed record StoredFile(string Name, long Length, string Sha256);

/// <summary>Local adapter for immutable snapshots on private, single-owner Unix filesystems.</summary>
internal static class RetentionStore
{
    internal const int MetadataLimit = 8 << 20;
    internal const long ObjectLimit = 1L << 30;

    private static readonly JsonSerializerOptions Contracts = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static void Require(bool condition)
    {
        if (!condition)
            throw new InvalidDataException();
    }

    internal static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static T Read<T>(string path) where T : class =>
        JsonSerializer.Deserialize<T>(Bytes(path), Contracts) ?? throw new InvalidDataException();

    internal static JsonElement Parse(byte[] bytes) =>
        JsonElement.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });

    /// <summary>Read small JSON only, checking the limit before allocation and rejecting changed length.</summary>
    internal static byte[] Bytes(string path)
    {
        using var input = Open(path, MetadataLimit);
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        Require(input.ReadByte() == -1);
        return bytes;
    }

    /// <summary>Require an absolute physical path, including every existing parent and dangling leaf.</summary>
    internal static void Physical(string path)
    {
        Require(Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path && !Path.EndsInDirectorySeparator(path));
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
            Require(new FileInfo(part).LinkTarget is null && new DirectoryInfo(part).LinkTarget is null);
    }

    /// <summary>Keep publication, authority, capture and protected storage in separate trees.</summary>
    internal static void Separate(string first, string second)
    {
        Physical(first);
        Physical(second);
        Require(!Contains(first, second) && !Contains(second, first));

        static bool Contains(string parent, string child) =>
            (child + "/").StartsWith(Path.TrimEndingDirectorySeparator(parent) + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Stage on the destination volume. Only a completed tree can win the absent destination.</summary>
    internal static async Task<T> PublishAsync<T>(string destination, bool verifyOnly,
        Func<string, Task<T>> populate, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        var parent = Path.GetDirectoryName(destination)!;
        Physical(destination);
        Require(Directory.Exists(parent) && !Path.Exists(destination));
        var stage = PathUtils.PathUnder(parent, ".recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var published = false;
        try
        {
            var result = await populate(stage);
            token.ThrowIfCancellationRequested();
            if (!verifyOnly)
            {
                Directory.Move(stage, destination);
                published = true;
            }
            return result;
        }
        finally
        {
            if (!published)
                Directory.Delete(stage, recursive: true);
        }
    }

    private static FileStream Open(string path, long limit)
    {
        Physical(path);
        var file = new FileInfo(path);
        Require(file.Exists && file.Length > 0 && file.Length <= limit);
        return file.OpenRead();
    }

    /// <summary>Stream from a frozen source, flush the new file and independently re-read every byte.</summary>
    internal static async Task<StoredFile> CopyAsync(string source, string destination, string name,
        long limit, CancellationToken token)
    {
        using var input = Open(PathUtils.PathUnder(source, name), limit);
        var length = input.Length;
        Require(length > 0 && length <= limit);
        var target = PathUtils.PathUnder(destination, name);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[81920];
            long remaining = length;
            while (remaining > 0)
            {
                var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), token);
                Require(count > 0);
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                remaining -= count;
            }
            Require(input.ReadByte() == -1);
            output.Flush(flushToDisk: true);
        }

        var digest = hash.GetHashAndReset();
        using var stored = Open(target, limit);
        var downloaded = await SHA256.HashDataAsync(stored, token);
        Require(stored.Length == length && digest.SequenceEqual(downloaded));
        return new(name, length, Convert.ToHexStringLower(digest));
    }

    /// <summary>Reject extras, case aliases and partial uploads, including unlisted directories.</summary>
    internal static void ExactNames(string directory, IEnumerable<string> expected)
    {
        Physical(directory);
        var names = expected.ToHashSet(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            Require(names.Remove(Path.GetFileName(path)));
        Require(names.Count == 0);
    }
}
