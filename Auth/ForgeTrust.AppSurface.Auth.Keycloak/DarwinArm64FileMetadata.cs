using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Exposes the fields read from the Darwin ARM64 <c>struct stat</c> by Keycloak custody paths.</summary>
/// <remarks>
/// The layout was verified against the Darwin ARM64 SDK with <c>sizeof</c> and <c>offsetof</c>.
/// Callers qualify the platform, open the handle, and enforce the metadata checks for their operation.
/// </remarks>
[StructLayout(LayoutKind.Explicit, Size = 144)]
internal struct DarwinArm64FileMetadata
{
    private const ushort FileTypeMask = 0xf000;
    private const ushort DirectoryType = 0x4000;
    private const ushort RegularFileType = 0x8000;

    [FieldOffset(0)] internal int Device;
    [FieldOffset(4)] internal ushort Mode;
    [FieldOffset(6)] internal ushort Links;
    [FieldOffset(8)] internal ulong Inode;
    [FieldOffset(16)] internal uint Owner;
    [FieldOffset(80)] internal long BirthSeconds;
    [FieldOffset(88)] internal long BirthNanoseconds;
    [FieldOffset(96)] internal long Size;
    [FieldOffset(116)] internal uint Flags;

    /// <summary>Gets whether the descriptor refers to a directory.</summary>
    internal readonly bool IsDirectory => (Mode & FileTypeMask) == DirectoryType;

    /// <summary>Gets whether the descriptor refers to a regular file.</summary>
    internal readonly bool IsRegularFile => (Mode & FileTypeMask) == RegularFileType;

    /// <summary>Reads metadata for an already opened handle on a Darwin ARM64 process.</summary>
    /// <returns>Zero on success. The native error is available to the caller on failure.</returns>
    [DllImport("libSystem.B.dylib", EntryPoint = "fstat", SetLastError = true)]
    internal static extern int ReadNative(SafeFileHandle handle, out DarwinArm64FileMetadata metadata);
}

/// <summary>Defines the common Darwin ARM64 file-opening flags and native entry points.</summary>
/// <remarks>Callers qualify the host platform and supply the flags for their operation.</remarks>
internal static class DarwinArm64FileInterop
{
    // Darwin fcntl.h.
    internal const int OpenReadOnly = 0x0000;
    private const int OpenNonBlocking = 0x00000004;
    private const int OpenNoFollow = 0x00000100;
    internal const int OpenDirectoryOnly = 0x00100000;
    private const int OpenCloseOnExec = 0x01000000;
    private const int OpenNoFollowAny = 0x20000000;

    /// <summary>Opens without blocking, descriptor inheritance across exec, or following a final symlink.</summary>
    internal const int OpenNoFollowLeafFlags = OpenNonBlocking | OpenCloseOnExec | OpenNoFollow;

    /// <summary>Opens without blocking, descriptor inheritance across exec, or following any symlink in the path.</summary>
    internal const int OpenNoFollowAnyFlags = OpenNonBlocking | OpenCloseOnExec | OpenNoFollowAny;

    /// <summary>Opens a UTF-8 path using the caller's Darwin flags.</summary>
    /// <returns>A nonnegative descriptor on success. The native error is available on failure.</returns>
    [DllImport("libSystem.B.dylib", EntryPoint = "open", SetLastError = true)]
    internal static extern int OpenNative([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    /// <summary>Opens a UTF-8 path relative to an open directory using the caller's Darwin flags.</summary>
    /// <returns>A nonnegative descriptor on success. The native error is available on failure.</returns>
    [DllImport("libSystem.B.dylib", EntryPoint = "openat", SetLastError = true)]
    internal static extern int OpenAtNative(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
}
