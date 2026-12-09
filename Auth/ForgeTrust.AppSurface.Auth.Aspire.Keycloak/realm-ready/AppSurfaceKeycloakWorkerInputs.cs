using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Qualifies and reads file-backed declarations shared by worker modes.</summary>
internal static class AppSurfaceKeycloakWorkerInputs
{
    /// <summary>Qualifies the private bindings, then reads the public declaration and private bindings in order.</summary>
    /// <param name="desiredPath">The public desired realm declaration.</param>
    /// <param name="bindingsPath">The private runtime bindings subject to the worker's read-only mode rule.</param>
    /// <returns>The two bounded declarations decoded with the configured worker's case-insensitive property names.</returns>
    /// <exception cref="InvalidDataException">The protected file or either declaration fails input qualification.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform does not provide Unix file permissions.</exception>
    internal static (RealmReconcileDesired Desired, KeycloakWorkerBindings Bindings) ReadReconciliationInputs(
        string desiredPath, string bindingsPath)
    {
        const UnixFileMode prohibitedModes = UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
            | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        ValidateProtectedInput(bindingsPath, prohibitedModes);

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var desired = ReadBoundedJson<RealmReconcileDesired>(desiredPath,
            KeycloakWorkerProtocol.MaximumSerializedRealmDeclarationBytes, options: options);
        var bindings = ReadBoundedJson<KeycloakWorkerBindings>(bindingsPath,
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
    /// <exception cref="PlatformNotSupportedException">Unix mode checks are required on an unsupported platform.</exception>
    internal static T ReadProtectedJson<T>(string path, int maximumBytes, int minimumBytes,
        UnixFileMode prohibitedModes = 0) where T : class
    {
        ValidateProtectedInput(path, prohibitedModes);
        return ReadBoundedJson<T>(path, maximumBytes, minimumBytes);
    }

    private static void ValidateProtectedInput(string path, UnixFileMode prohibitedModes)
    {
        if (prohibitedModes != 0 && OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();

        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget is not null)
            throw new InvalidDataException();
        if (prohibitedModes != 0 && !OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & prohibitedModes) != 0)
            throw new InvalidDataException();
    }

    /// <summary>Decodes one non-null JSON declaration from the bytes admitted by the opened file's length.</summary>
    /// <remarks>Read buffers cover the admitted length and one EOF probe.</remarks>
    /// <typeparam name="T">The JSON declaration type.</typeparam>
    /// <param name="path">The input file to read.</param>
    /// <param name="maximumBytes">The inclusive upper byte limit.</param>
    /// <param name="minimumBytes">The inclusive lower byte limit.</param>
    /// <param name="options">Optional serializer settings for the worker input contract.</param>
    /// <returns>The non-null declaration.</returns>
    /// <exception cref="InvalidDataException">The file violates the admitted size or has no declaration.</exception>
    private static T ReadBoundedJson<T>(string path, int maximumBytes, int minimumBytes = 0,
        JsonSerializerOptions? options = null) where T : class
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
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
