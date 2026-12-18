using System.Runtime.InteropServices;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Handles the realm-ready worker's volume metadata and new-volume initialization commands.</summary>
internal static class AppSurfaceKeycloakVolumeCommands
{
    private const int MaximumRootIdentityCharacters = 256;

    /// <summary>Runs a recognized volume command using the worker's fixed native readers and initializer.</summary>
    /// <param name="args">The exact worker command arguments.</param>
    /// <param name="volumeRoot">The fixed mounted volume root.</param>
    /// <param name="standardOutput">The JSON result writer.</param>
    /// <param name="standardError">The safe failure writer.</param>
    /// <returns>The command exit code, or null when the arguments select another worker mode.</returns>
    internal static int? TryRun(string[] args, string volumeRoot, TextWriter standardOutput, TextWriter standardError)
    {
        var metadataResult = RunVolumeMetadataCommand(
            args, volumeRoot, standardOutput, standardError,
            KeycloakVolumeIncarnation.Read,
            KeycloakVolumeIncarnation.ReadOwnership,
            KeycloakVolumeIncarnation.ReadPinnedDatabaseOwnership);
        if (metadataResult is { } exitCode) return exitCode;

        return args switch
        {
            [KeycloakWorkerProtocol.InitializeVolume, var uid, var expectedRoot] =>
                RunInitializeVolumeCommand(volumeRoot, uid, standardError, InitializeNativeVolume, expectedRoot),
            [KeycloakWorkerProtocol.InitializeVolume, var uid] =>
                RunInitializeVolumeCommand(volumeRoot, uid, standardError, InitializeNativeVolume),
            _ => null
        };
    }

    /// <summary>Runs a volume metadata command while keeping native reads behind injectable, guarded readers.</summary>
    /// <param name="args">The exact worker command arguments.</param>
    /// <param name="volumeRoot">The fixed mounted volume root.</param>
    /// <param name="standardOutput">The JSON result writer.</param>
    /// <param name="standardError">The safe failure writer.</param>
    /// <param name="readIncarnation">The root incarnation reader, Linux ARM64 guarded in production.</param>
    /// <param name="readOwnership">The root incarnation and UID/GID reader, Linux ARM64 guarded in production.</param>
    /// <param name="readPinnedDatabaseOwnership">The no-follow pinned H2 owner reader, Linux ARM64 guarded in production.</param>
    /// <returns>The command exit code, or null when the arguments select another worker mode.</returns>
    internal static int? RunVolumeMetadataCommand(
        string[] args,
        string volumeRoot,
        TextWriter standardOutput,
        TextWriter standardError,
        Func<string, KeycloakVolumeIncarnation> readIncarnation,
        Func<string, (KeycloakVolumeIncarnation Incarnation, uint Uid, uint Gid)> readOwnership,
        Func<string, (uint Uid, uint Gid)?> readPinnedDatabaseOwnership)
    {
        if (args is [KeycloakWorkerProtocol.VolumeIncarnation])
        {
            try
            {
                var incarnation = readIncarnation(volumeRoot);
                standardOutput.WriteLine(JsonSerializer.Serialize(incarnation, KeycloakWorkerProtocol.VolumeMetadataJson));
                return 0;
            }
            catch { standardError.WriteLine("AppSurface Keycloak volume identity unavailable."); return 1; }
        }
        if (args is [KeycloakWorkerProtocol.VolumeOwnership])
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
            catch { standardError.WriteLine("AppSurface Keycloak volume ownership unavailable."); return 1; }
        }
        return null;
    }

    /// <summary>Validates the initializer arguments and reports failures without echoing native details.</summary>
    /// <param name="volumeRoot">The fixed mounted volume root.</param>
    /// <param name="uidText">The requested nonzero numeric UID.</param>
    /// <param name="standardError">The safe failure writer.</param>
    /// <param name="initializeVolume">The guarded volume initializer.</param>
    /// <param name="expectedRootJson">The complete, bounded root identity recorded by the supervised observer.
    /// A null argument selects the legacy fixture command form.</param>
    /// <returns>The initializer's exit status, or one when the arguments or operation are invalid.</returns>
    internal static int RunInitializeVolumeCommand(string volumeRoot, string uidText, TextWriter standardError,
        Func<string, uint, KeycloakVolumeIncarnation?, int> initializeVolume, string? expectedRootJson = null)
    {
        if (!uint.TryParse(uidText, out var uid) || uid is 0 or uint.MaxValue) return 1;

        KeycloakVolumeIncarnation? expectedRoot = null;
        if (expectedRootJson is not null)
        {
            if (expectedRootJson.Length > MaximumRootIdentityCharacters) return 1;
            try { expectedRoot = JsonSerializer.Deserialize<KeycloakVolumeIncarnation>(expectedRootJson, KeycloakWorkerProtocol.VolumeMetadataJson); }
            catch (JsonException) { return 1; }
            if (expectedRoot is null) return 1;
        }

        try { return initializeVolume(volumeRoot, uid, expectedRoot); }
        catch { standardError.WriteLine("AppSurface Keycloak new-volume initialization failed."); return 1; }
    }

    /// <summary>Runs the guarded native initializer against the worker's fixed volume root.</summary>
    /// <param name="volumeRoot">The fixed mounted volume root.</param>
    /// <param name="uid">The validated nonzero UID.</param>
    /// <param name="expectedRoot">The root recorded before launch, or null for the legacy fixture.</param>
    /// <returns>Zero only when the root is admitted and keeps its identity through the write.</returns>
    private static int InitializeNativeVolume(string volumeRoot, uint uid, KeycloakVolumeIncarnation? expectedRoot)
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
