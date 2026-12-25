using System.Text.RegularExpressions;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Independent approval for one local, inspected 26.8.2 server and its public theme settings.</summary>
/// <param name="PlanDigest">Approved lowercase SHA-256 of the captured recipe, policy and input inventory.</param>
/// <param name="Image">Approved tagged repository reference pinned to the final Linux ARM64 platform manifest.</param>
/// <param name="Profile">The exact launcher, theme and public origins reviewed together with that plan.</param>
/// <param name="ExistingVolume">Independent approval for a test-owned volume. Omit for new or disposable data.</param>
/// <remarks>Never copy approval pins from the candidate inspection. This declaration grants no release authority.</remarks>
public sealed record AppSurfaceKeycloakBrandedImageReview(
    string PlanDigest, AppSurfaceKeycloakImageReference Image, AppSurfaceKeycloakBrandedProfile Profile,
    AppSurfaceKeycloakBrandedVolumeReview? ExistingVolume = null);

/// <summary>Specifies the closed wrapper and login theme contract for a supervised server.</summary>
/// <param name="EntrypointPath">One executable /opt/keycloak/bin/&lt;name&gt;-entrypoint.sh without arguments.</param>
/// <param name="EntrypointSha256">Reviewed lowercase SHA-256 of the complete wrapper bytes.</param>
/// <param name="SettingPrefix">Two to 32 uppercase ASCII letters or digits, starting with a letter.
/// The server receives only this prefix followed by _PRIVACY_URL, _TERMS_URL and _SUPPORT_URL.</param>
/// <param name="LegalOrigin">Exact public HTTPS DNS origin for /privacy/ and /terms/, without a trailing slash.</param>
/// <param name="SupportOrigin">Exact public HTTPS DNS origin for /support/, without a trailing slash.</param>
/// <param name="ThemeName">Login theme name under /opt/keycloak/themes, matching the mounted source.</param>
/// <param name="TemplatePath">The single copied template, login/footer.ftl or login/login.ftl.</param>
/// <param name="TemplateSha256">Lowercase SHA-256 of the upstream theme/base/ member before customization.</param>
/// <remarks>Review the wrapper for exact URL validation and exec forwarding to kc.sh. There are no shell,
/// additional environment or credential options. The captured plan pins all customized theme bytes.</remarks>
public sealed partial record AppSurfaceKeycloakBrandedProfile(
    string EntrypointPath, string EntrypointSha256, string SettingPrefix, string LegalOrigin, string SupportOrigin,
    string ThemeName, string TemplatePath, string TemplateSha256)
{
    /// <summary>Checks the same absolute wrapper pathname at approval and Docker inventory time.</summary>
    internal static bool IsWrapper(string? path) => path is not null && WrapperPattern().IsMatch(path);

    /// <summary>Identifies the public namespace, excluding Keycloak, JVM and runtime configuration prefixes.</summary>
    internal static bool IsSettingPrefix(string? prefix) =>
        prefix is not (null or "KC" or "KCRAW" or "JAVA" or "JDK" or "QUARKUS" or "OTEL")
        && PrefixPattern().IsMatch(prefix);

    /// <summary>Restricts approval to canonical DNS origins without ports, paths, wildcards or URI normalization.</summary>
    internal bool IsValid() =>
        IsWrapper(EntrypointPath) && IsSettingPrefix(SettingPrefix)
        && IsOrigin(LegalOrigin) && IsOrigin(SupportOrigin)
        && AppSurfaceKeycloakThemeOptions.IsValidThemeName(ThemeName)
        && TemplatePath is "login/footer.ftl" or "login/login.ftl";

    private static bool IsOrigin(string? origin) =>
        origin is { Length: <= 261 } && OriginPattern().IsMatch(origin)
        && !origin.EndsWith(".localhost", StringComparison.Ordinal);

    [GeneratedRegex(@"\A/opt/keycloak/bin/[a-z][a-z0-9-]{1,47}-entrypoint\.sh\z")]
    private static partial Regex WrapperPattern();

    [GeneratedRegex(@"\A[A-Z][A-Z0-9]{1,31}\z")]
    private static partial Regex PrefixPattern();

    [GeneratedRegex(@"\Ahttps://(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}\z")]
    private static partial Regex OriginPattern();
}

/// <summary>Authorizes exactly one existing, test-owned 26.8.2 volume on a particular local daemon.</summary>
/// <param name="DaemonId">Independent Docker daemon identity.</param>
/// <param name="Name">The local volume name previously used for this test.</param>
/// <param name="CreatedAt">Exact Docker creation timestamp string.</param>
/// <param name="Mountpoint">Absolute daemon mountpoint.</param>
/// <param name="DeviceMajor">Root filesystem device major number.</param>
/// <param name="DeviceMinor">Root filesystem device minor number.</param>
/// <param name="Inode">Nonzero root directory inode number.</param>
/// <param name="BirthSeconds">Positive root birth time in Unix seconds.</param>
/// <param name="BirthNanoseconds">Nanosecond fraction of the birth time, below one billion.</param>
/// <remarks>Record all fields independently before reuse. A UID alone establishes neither identity nor H2 compatibility.</remarks>
public sealed record AppSurfaceKeycloakBrandedVolumeReview(
    string DaemonId, string Name, string CreatedAt, string Mountpoint,
    uint DeviceMajor, uint DeviceMinor, ulong Inode, long BirthSeconds, uint BirthNanoseconds)
{
    /// <summary>Reconstructs the exact identity compared with the worker's read-only observation.</summary>
    internal SupervisedKeycloakOwnership.VolumeIdentity Identity =>
        new(Name, CreatedAt, Mountpoint, new(DeviceMajor, DeviceMinor, Inode, BirthSeconds, BirthNanoseconds));
}
