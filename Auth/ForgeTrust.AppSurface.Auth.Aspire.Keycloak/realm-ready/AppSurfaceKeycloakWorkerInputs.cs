using System.Runtime.InteropServices;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;
using Microsoft.Win32.SafeHandles;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Qualifies and reads file-backed declarations shared by worker modes.</summary>
internal static class AppSurfaceKeycloakWorkerInputs
{
    /// <summary>Qualifies the private bindings, then reads the public declaration and private bindings in order.</summary>
    /// <param name="desiredPath">The public desired realm declaration.</param>
    /// <param name="bindingsPath">The private runtime bindings subject to the worker's read-only mode rule.</param>
    /// <returns>The two bounded declarations decoded with the configured worker's case-insensitive property names.</returns>
    /// <exception cref="InvalidDataException">The protected file or either declaration fails input qualification.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform cannot qualify protected input handles.</exception>
    internal static (RealmReconcileDesired Desired, KeycloakWorkerBindings Bindings) ReadReconciliationInputs(
        string desiredPath, string bindingsPath)
    {
        const UnixFileMode prohibitedModes = UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
            | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        using var bindingsFile = OpenProtectedInput(bindingsPath, prohibitedModes);

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        RealmReconcileDesired desired;
        using (var desiredFile = new FileStream(desiredPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1))
            desired = ReadBoundedJson<RealmReconcileDesired>(desiredFile,
                KeycloakWorkerProtocol.MaximumSerializedRealmDeclarationBytes, options: options);
        var bindings = ReadBoundedJson<KeycloakWorkerBindings>(bindingsFile,
            KeycloakWorkerProtocol.MaximumSerializedWorkerBindingsBytes, options: options);
        return (desired, bindings);
    }

    /// <summary>Reads bounded JSON from a protected file after checking its leaf and any prohibited Unix mode bits.</summary>
    /// <typeparam name="T">The JSON declaration type.</typeparam>
    /// <param name="path">The input file to qualify before opening it.</param>
    /// <param name="maximumBytes">The inclusive upper byte limit.</param>
    /// <param name="minimumBytes">The inclusive lower byte limit.</param>
    /// <param name="prohibitedModes">The forbidden mode bits for this input. Zero applies only the leaf check.</param>
    /// <returns>The non-null declaration.</returns>
    /// <exception cref="InvalidDataException">The file is missing, linked, or violates its mode or declaration bounds.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform cannot qualify protected input handles.</exception>
    internal static T ReadProtectedJson<T>(string path, int maximumBytes, int minimumBytes,
        UnixFileMode prohibitedModes = 0) where T : class
    {
        using var file = OpenProtectedInput(path, prohibitedModes);
        return ReadBoundedJson<T>(file, maximumBytes, minimumBytes);
    }

    /// <summary>Opens a regular input without following its final symlink and verifies mode bits on the opened handle.</summary>
    /// <param name="path">The path naming the protected input.</param>
    /// <param name="prohibitedModes">The mode bits the opened file must omit.</param>
    /// <returns>A read-only stream over the qualified file. The caller owns its disposal.</returns>
    /// <exception cref="InvalidDataException">The open or file qualification failed.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform cannot qualify protected input handles.</exception>
    internal static FileStream OpenProtectedInput(string path, UnixFileMode prohibitedModes)
    {
        var fullPath = Path.GetFullPath(path);
        var isMacOS = OperatingSystem.IsMacOS();
        var descriptor = isMacOS
            ? DarwinArm64FileInterop.OpenNative(fullPath, DarwinArm64FileInterop.OpenReadOnly | DarwinArm64FileInterop.OpenNoFollow
                | DarwinArm64FileInterop.OpenNonBlocking | DarwinArm64FileInterop.OpenCloseOnExec)
            : OpenLinux(fullPath);
        if (descriptor < 0) throw new InvalidDataException();

        var handle = new SafeFileHandle((nint)descriptor, ownsHandle: true);
        try
        {
            var mode = isMacOS ? ReadDarwinMode(handle) : ReadLinuxMode(descriptor);
            // Native stat modes include file-type bits as well as the UnixFileMode bits.
            const ushort permissionBits = 0x0fff;
            if (((UnixFileMode)(mode & permissionBits) & prohibitedModes) != 0) throw new InvalidDataException();
            return new FileStream(handle, FileAccess.Read, bufferSize: 1);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static ushort ReadDarwinMode(SafeFileHandle handle)
    {
        // The SDK's 64-bit inode layout is the same on both architectures; Intel uses a separate entry point.
        var status = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? ReadDarwinIntelStat(handle, out var metadata)
            : DarwinArm64FileMetadata.ReadNative(handle, out metadata);
        if (status != 0 || !metadata.IsRegularFile)
            throw new InvalidDataException();
        return metadata.Mode;
    }

    private static int OpenLinux(string path)
    {
        if (!OperatingSystem.IsLinux() || !BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException();

        const int nonBlocking = 1 << 11;
        const int closeOnExec = 1 << 19;
        var noFollow = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm or Architecture.Arm64 => 1 << 15,
            Architecture.X86 or Architecture.X64 => 1 << 17,
            _ => throw new PlatformNotSupportedException()
        };
        return OpenLinuxNative(path, nonBlocking | closeOnExec | noFollow);
    }

    private static ushort ReadLinuxMode(int descriptor)
    {
        const int atEmptyPath = 0x1000;
        const uint required = LinuxArm64Statx.TypeField | LinuxArm64Statx.ModeField;
        var buffer = new byte[LinuxArm64Statx.BufferSize];
        if (LinuxArm64Statx.ReadNative(descriptor, "", atEmptyPath, required, buffer) != 0)
            throw new InvalidDataException();

        // statx has the same fixed result layout on the Linux architectures qualified above.
        var metadata = new LinuxArm64Statx(buffer);
        if (!metadata.HasFields(required) || !LinuxArm64Statx.IsRegularFile(metadata.Mode))
            throw new InvalidDataException();
        return metadata.Mode;
    }

    [DllImport("libSystem.B.dylib", EntryPoint = "fstat$INODE64")]
    private static extern int ReadDarwinIntelStat(SafeFileHandle handle, out DarwinArm64FileMetadata metadata);

    [DllImport("libc", EntryPoint = "open")]
    private static extern int OpenLinuxNative([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    /// <summary>Decodes one non-null JSON declaration from the bytes admitted by the opened file's length.</summary>
    /// <remarks>Read buffers cover the admitted length and one EOF probe.</remarks>
    /// <typeparam name="T">The JSON declaration type.</typeparam>
    /// <param name="file">The opened input stream, positioned at the start of the file.</param>
    /// <param name="maximumBytes">The inclusive upper byte limit.</param>
    /// <param name="minimumBytes">The inclusive lower byte limit.</param>
    /// <param name="options">Optional serializer settings for the worker input contract.</param>
    /// <returns>The non-null declaration.</returns>
    /// <exception cref="InvalidDataException">The file violates the admitted size or has no declaration.</exception>
    private static T ReadBoundedJson<T>(FileStream file, int maximumBytes, int minimumBytes = 0,
        JsonSerializerOptions? options = null) where T : class
    {
        var length = file.Length;
        if (length < minimumBytes || length > maximumBytes)
            throw new InvalidDataException();

        var bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1)
            throw new InvalidDataException();

        return JsonSerializer.Deserialize<T>(bytes, options) ?? throw new InvalidDataException();
    }
}
