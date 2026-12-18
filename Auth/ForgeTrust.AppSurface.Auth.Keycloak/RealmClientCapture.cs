using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using static ForgeTrust.AppSurface.Auth.Keycloak.DarwinArm64FileInterop;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Internal macOS ARM64 profile for an owner-managed immutable captured client file.</summary>
/// <remarks>
/// Root ancestors remain trusted. No-follow opens anchor the private case and custody directories;
/// fstat checks the opened file identity. UF_IMMUTABLE prevents ordinary mutation but its owner can
/// remove the flag: this is not isolation from malicious code running as the same user or root.
/// </remarks>
internal static class RealmClientCapture
{
    private const uint Immutable = 2;

    /// <summary>Captures one opaque UTF-8 client credential under an already held run owner.</summary>
    internal static void Capture(string root, string runId, string value) => Capture(root, runId, value, null, null);

    /// <summary>Captures one opaque UTF-8 client credential and its optional authority/client identity.</summary>
    internal static void Capture(
        string root,
        string runId,
        string value,
        string? authority = null,
        string? clientId = null)
    {
        var bytes = KeycloakClientCredentialText.EncodeForCapture(value);
        try
        {
            CaptureCore(root, runId, bytes, authority, clientId);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void CaptureCore(string root, string runId, byte[] bytes, string? authority, string? clientId)
    {
        if (!KeycloakWorkerProtocol.IsOwnerId(runId)) throw new InvalidDataException("Invalid capture run.");
        if ((authority is null) != (clientId is null)) throw new InvalidDataException("Capture identity is incomplete.");
        var normalizedAuthority = authority is null ? null : KeycloakClientCredentialReference.NormalizeAuthority(authority);
        if (clientId is not null) KeycloakClientCredentialReference.ValidateClientId(clientId);
        if (!IsSupportedPlatform()) throw UnsupportedPlatform();
        using var rootHandle = Open(root, OpenNoFollowAnyFlags | OpenDirectoryOnly);
        ValidateDirectory(Inspect(rootHandle));
        var directory = CustodyPath(root);
        if (Path.Exists(directory) || new DirectoryInfo(directory).LinkTarget is not null) throw new IOException("Capture directory exists.");
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var directoryHandle = OpenRelative(rootHandle, "client-custody", OpenDirectoryOnly);
        ValidateDirectory(Inspect(directoryHandle));
        var path = CustodyPath(root, "client.secret");
        using (var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 1,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        }))
        {
            file.Write(bytes);
            file.Flush(true);
        }
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        using var handle = Open(path, OpenNoFollowAnyFlags);
        if (fchflags(handle, Immutable) != 0) throw new IOException("Capture sealing failed.");
        var stat = Inspect(handle);
        ValidateFile(stat);
        var identity = new Identity(
            runId,
            stat.Device,
            stat.Inode,
            stat.BirthSeconds,
            stat.BirthNanoseconds,
            DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(),
            bytes.Length,
            normalizedAuthority,
            clientId);
        var identityPath = CustodyPath(root, "identity.json");
        File.WriteAllText(identityPath, JsonSerializer.Serialize(identity));
        File.SetUnixFileMode(identityPath, UnixFileMode.UserRead);
    }

    /// <summary>Reads one unexpired same-run capture after verifying its opened identity and private modes.</summary>
    internal static string Read(string root, string runId) => ReadCore(root, runId, null, null, verifyIdentity: false);

    /// <summary>Reads one capture only when its stored authority and client identity match exactly.</summary>
    internal static string Read(string root, string runId, string expectedAuthority, string expectedClientId)
    {
        var normalizedAuthority = KeycloakClientCredentialReference.NormalizeAuthority(expectedAuthority);
        KeycloakClientCredentialReference.ValidateClientId(expectedClientId);
        return ReadCore(root, runId, normalizedAuthority, expectedClientId, verifyIdentity: true);
    }

    private static string ReadCore(string root, string runId, string? expectedAuthority, string? expectedClientId, bool verifyIdentity)
    {
        if (!IsSupportedPlatform()) throw UnsupportedPlatform();
        if (!KeycloakWorkerProtocol.IsOwnerId(runId)) throw new InvalidDataException("Invalid capture run.");
        using var caseHandle = Open(root, OpenNoFollowAnyFlags | OpenDirectoryOnly);
        ValidateDirectory(Inspect(caseHandle));
        using var directory = OpenRelative(caseHandle, "client-custody", OpenDirectoryOnly);
        ValidateDirectory(Inspect(directory));
        using var identityHandle = OpenRelative(directory, "identity.json", OpenReadOnly);
        var identityStat = Inspect(identityHandle);
        if (!identityStat.IsRegularFile || (identityStat.Mode & 0xfff) != 0x100
            || identityStat.Owner != getuid() || identityStat.Links != 1 || identityStat.Size > 16_384)
            throw new InvalidDataException("Capture descriptor rejected.");
        using var metadata = new FileStream(identityHandle, FileAccess.Read);
        var expected = JsonSerializer.Deserialize<Identity>(metadata) ?? throw new InvalidDataException();
        if (expected.RunId != runId || DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= expected.ExpiresUnixSeconds)
            throw new InvalidDataException("Capture expired or wrong run.");
        if (expected.SecretByteLength is < 1 or > KeycloakClientCredentialText.MaximumBytes)
            throw new InvalidDataException("Capture descriptor rejected.");
        if (verifyIdentity && (!string.Equals(expected.Authority, expectedAuthority, StringComparison.Ordinal)
            || !string.Equals(expected.ClientId, expectedClientId, StringComparison.Ordinal)))
            throw new InvalidDataException("Capture belongs to a different client identity.");
        using var fileHandle = OpenRelative(directory, "client.secret", OpenReadOnly);
        var before = Inspect(fileHandle);
        ValidateFile(before);
        if (expected.Device != before.Device || expected.Inode != before.Inode
            || expected.BirthSeconds != before.BirthSeconds || expected.BirthNanoseconds != before.BirthNanoseconds
            || expected.SecretByteLength != before.Size)
            throw new InvalidDataException("Capture incarnation changed.");
        using var file = new FileStream(fileHandle, FileAccess.Read, bufferSize: 1);
        var bytes = new byte[checked((int)before.Size)];
        try
        {
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1 || !before.Equals(Inspect(fileHandle))) throw new InvalidDataException();
            string value;
            try
            {
                value = KeycloakClientCredentialText.Decode(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new InvalidDataException("Capture credential is not valid UTF-8.");
            }
            if (!KeycloakClientCredentialText.IsValid(value)) throw new InvalidDataException("Capture credential is invalid.");
            // Never export the bytes, their hash, or a credential-derived acknowledgment.
            return value;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Removes the immutable flag only after the caller proves all owned readers have stopped.</summary>
    internal static void UnsealForOwnedCleanup(string root)
    {
        if (!IsSupportedPlatform()) throw UnsupportedPlatform();
        var path = CustodyPath(root, "client.secret");
        if (new FileInfo(path).LinkTarget is not null) return; // Delete the owned link, never unseal its target.
        if (!File.Exists(path)) return;
        using var file = Open(path, OpenNoFollowAnyFlags);
        var stat = Inspect(file);
        if (stat.Owner != getuid() || !stat.IsRegularFile) throw new InvalidDataException();
        if (fchflags(file, stat.Flags & ~Immutable) != 0) throw new IOException("Owned unseal failed.");
    }

    private static void ValidateFile(DarwinArm64FileMetadata stat)
    {
        if (!stat.IsRegularFile || (stat.Mode & 0xfff) != 0x100 || stat.Owner != getuid()
            || stat.Links != 1 || stat.Size is < 1 or > KeycloakClientCredentialText.MaximumBytes || (stat.Flags & Immutable) == 0)
            throw new InvalidDataException("Capture file rejected.");
    }

    private static void ValidateDirectory(DarwinArm64FileMetadata stat)
    {
        if (!stat.IsDirectory || (stat.Mode & 0xfff) != 0x1c0 || stat.Owner != getuid())
            throw new InvalidDataException("Private directory rejected.");
    }

    /// <summary>Builds a path to the custody directory or one of its fixed members.</summary>
    /// <remarks>
    /// Keep this library BCL-only because it is part of the standalone worker's runtime closure. Callers pass only the
    /// known custody member names, while native handle checks remain anchored to the opened directory descriptors.
    /// </remarks>
    private static string CustodyPath(string root, params string[] members)
    {
        var segments = new string[members.Length + 2];
        segments[0] = root;
        segments[1] = "client-custody";
        members.CopyTo(segments, 2);
        return Path.Combine(segments);
    }

    private static SafeFileHandle Open(string path, int flags)
    {
        var fd = OpenNative(path, flags);
        if (fd < 0) throw new IOException("Capture open rejected.");
        return new SafeFileHandle((IntPtr)fd, true);
    }

    private static SafeFileHandle OpenRelative(SafeFileHandle parent, string name, int flags)
    {
        var fd = OpenAtNative(parent, name, flags | OpenNoFollowLeafFlags);
        if (fd < 0) throw new IOException("Capture component rejected.");
        return new SafeFileHandle((IntPtr)fd, true);
    }

    private static DarwinArm64FileMetadata Inspect(SafeFileHandle file)
    {
        if (DarwinArm64FileMetadata.ReadNative(file, out var stat) != 0) throw new IOException("Capture inventory unavailable.");
        return stat;
    }

    [System.Runtime.Versioning.SupportedOSPlatformGuard("macos")]
    private static bool IsSupportedPlatform() =>
        OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    private static PlatformNotSupportedException UnsupportedPlatform() =>
        new("This custody experiment is macOS ARM64 only.");

    private sealed record Identity(
        string RunId,
        int Device,
        ulong Inode,
        long BirthSeconds,
        long BirthNanoseconds,
        long ExpiresUnixSeconds,
        long SecretByteLength,
        string? Authority,
        string? ClientId);

    [DllImport("libSystem.B.dylib", SetLastError = true)] private static extern int fchflags(SafeFileHandle fd, uint flags);
    [DllImport("libSystem.B.dylib")] private static extern uint getuid();
}
