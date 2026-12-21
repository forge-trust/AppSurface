using System.Runtime.InteropServices;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Handles the realm-ready worker's volume metadata and new-volume initialization commands.</summary>
internal static class AppSurfaceKeycloakVolumeCommands
{
    private const int MaximumRootIdentityCharacters = 256;

    /// <summary>Writes one root incarnation as JSON, or returns one and reports only a safe failure.</summary>
    internal static int ReadIncarnation(string volumeRoot, TextWriter standardOutput, TextWriter standardError,
        Func<string, KeycloakVolumeIncarnation> readIncarnation)
    {
        try
        {
            var incarnation = readIncarnation(volumeRoot);
            standardOutput.WriteLine(JsonSerializer.Serialize(incarnation, KeycloakWorkerProtocol.VolumeMetadataJson));
            return 0;
        }
        catch (Exception error) when (!WorkerInvocation.IsProcessFatal(error))
        {
            standardError.WriteLine("AppSurface Keycloak volume identity unavailable.");
            return 1;
        }
    }

    /// <summary>Reads both owners before emitting a single JSON line. A missing database has a null owner.</summary>
    internal static int ReadOwnership(string volumeRoot, TextWriter standardOutput, TextWriter standardError,
        Func<string, (KeycloakVolumeIncarnation Incarnation, uint Uid, uint Gid)> readOwnership,
        Func<string, (uint Uid, uint Gid)?> readPinnedDatabaseOwnership)
    {
        try
        {
            var (incarnation, uid, gid) = readOwnership(volumeRoot);
            var database = readPinnedDatabaseOwnership(volumeRoot);
            var ownership = new KeycloakWorkerVolumeOwnership(incarnation, uid, gid,
                database is { } owner ? new KeycloakWorkerDatabaseOwnership(owner.Uid, owner.Gid) : null);
            standardOutput.WriteLine(JsonSerializer.Serialize(ownership, KeycloakWorkerProtocol.VolumeMetadataJson));
            return 0;
        }
        catch (Exception error) when (!WorkerInvocation.IsProcessFatal(error))
        {
            standardError.WriteLine("AppSurface Keycloak volume ownership unavailable.");
            return 1;
        }
    }

    /// <summary>Validates the initializer arguments and reports failures without echoing native details.</summary>
    /// <param name="volumeRoot">The fixed mounted volume root.</param>
    /// <param name="uid">The requested nonzero numeric UID.</param>
    /// <param name="standardError">The safe failure writer.</param>
    /// <param name="initializeVolume">The guarded volume initializer.</param>
    /// <param name="expectedRootJson">The complete, bounded root identity recorded by the supervised observer.
    /// A null argument selects the legacy fixture command form.</param>
    /// <returns>The initializer's exit status, or one when the arguments or operation are invalid.</returns>
    internal static int RunInitializeVolumeCommand(string volumeRoot, uint uid, TextWriter standardError,
        Func<string, uint, KeycloakVolumeIncarnation?, int> initializeVolume, string? expectedRootJson = null)
    {
        if (uid is 0 or uint.MaxValue) return 1;

        KeycloakVolumeIncarnation? expectedRoot = null;
        if (expectedRootJson is not null)
        {
            if (expectedRootJson.Length > MaximumRootIdentityCharacters) return 1;
            try { expectedRoot = JsonSerializer.Deserialize<KeycloakVolumeIncarnation>(expectedRootJson, KeycloakWorkerProtocol.VolumeMetadataJson); }
            catch (JsonException) { return 1; }
            if (expectedRoot is null) return 1;
        }

        try { return initializeVolume(volumeRoot, uid, expectedRoot); }
        catch (Exception error) when (!WorkerInvocation.IsProcessFatal(error))
        {
            standardError.WriteLine("AppSurface Keycloak new-volume initialization failed.");
            return 1;
        }
    }

    /// <summary>Runs the guarded native initializer against the worker's fixed volume root.</summary>
    /// <param name="volumeRoot">The fixed mounted volume root.</param>
    /// <param name="uid">The validated nonzero UID.</param>
    /// <param name="expectedRoot">The root recorded before launch, or null for the legacy fixture.</param>
    /// <returns>Zero only when the root is admitted and keeps its identity through the write.</returns>
    internal static int InitializeNativeVolume(string volumeRoot, uint uid, KeycloakVolumeIncarnation? expectedRoot)
    {
        if (!OperatingSystem.IsLinux()) return 1;
        return InitializeVolumeCore(volumeRoot, uid,
            root => Directory.EnumerateFileSystemEntries(root).Any(),
            KeycloakVolumeIncarnation.Read,
            Chown,
            File.SetUnixFileMode,
            expectedRoot);
    }

    /// <summary>Initializes an empty volume in place and verifies that its root identity survived the update.</summary>
    /// <remarks>
    /// Production callers must apply the Linux and nonzero UID guards first. The identity reader is called before
    /// the ordered chown and mode update, then again afterward. When supplied, the recorded identity must match
    /// the first read before either write. Production readers enforce Linux ARM64 before chown.
    /// </remarks>
    /// <param name="volumeRoot">The fixed mounted volume root.</param>
    /// <param name="uid">The validated nonzero UID assigned to the new volume.</param>
    /// <param name="hasEntries">Checks whether any entry already exists in the root.</param>
    /// <param name="readIncarnation">Reads the root incarnation, including the production Linux ARM64 guard.</param>
    /// <param name="changeOwner">Changes the root UID and root GID and returns the native result.</param>
    /// <param name="setUnixFileMode">Sets the required owner/group access after ownership succeeds.</param>
    /// <param name="expectedRoot">The root recorded before launch, or null for the legacy fixture.</param>
    /// <returns>Zero only when the root is admitted and keeps its identity through the write.</returns>
    internal static int InitializeVolumeCore(
        string volumeRoot,
        uint uid,
        Func<string, bool> hasEntries,
        Func<string, KeycloakVolumeIncarnation> readIncarnation,
        Func<string, uint, uint, int> changeOwner,
        Action<string, UnixFileMode> setUnixFileMode,
        KeycloakVolumeIncarnation? expectedRoot = null)
    {
        if (hasEntries(volumeRoot)) return 1;
        var before = readIncarnation(volumeRoot);
        if (expectedRoot is not null && before != expectedRoot) return 1;
        if (changeOwner(volumeRoot, uid, 0) != 0) return 1;
        setUnixFileMode(volumeRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);
        return before == readIncarnation(volumeRoot) ? 0 : 1;
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "chown")]
    private static extern int Chown(string path, uint owner, uint group);
}
