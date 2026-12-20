using System.Runtime.InteropServices;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Provides the Linux file-open flags and native path-open operation shared by Keycloak readers.</summary>
internal static class LinuxFileInterop
{
    internal const int OpenDirectoryArm = 0x00004000;
    internal const int OpenNoFollowArm = 0x00008000;
    internal const int OpenNoFollowX86 = 0x00020000;
    internal const int OpenNonBlocking = 0x00000800;
    internal const int OpenCloseOnExec = 0x00080000;
    internal const int AtEmptyPath = 0x00001000;

    /// <summary>Opens a UTF-8 path using the caller's Linux flags.</summary>
    /// <returns>A nonnegative descriptor on success. The native error is available on failure.</returns>
    [DllImport("libc", SetLastError = true, EntryPoint = "open")]
    internal static extern int OpenNative(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags);
}
