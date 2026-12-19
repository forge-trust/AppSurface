namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>
/// Exposes secret-safe evidence for a validated Keycloak login theme registration.
/// </summary>
/// <param name="Name">The validated Keycloak theme name.</param>
/// <param name="BaseImage">The canonical immutable Keycloak base-image reference.</param>
/// <param name="Platform">The exact-image evidence platform.</param>
/// <param name="ManifestDigest">The deterministic source-manifest digest.</param>
/// <param name="TemplateBaselineDigest">The optional reviewed upstream template-baseline digest.</param>
public sealed record AppSurfaceKeycloakThemeRegistration(
    string Name,
    string BaseImage,
    string Platform,
    string ManifestDigest,
    string? TemplateBaselineDigest = null);

/// <summary>
/// Holds validated theme-registration state, including the resolved source directory and development-only paths that
/// are excluded from immutable image evidence.
/// </summary>
/// <param name="SourceDirectory">The resolved application-owned theme source directory.</param>
/// <param name="Manifest">The deterministic manifest of the complete validated source tree.</param>
/// <param name="BaseImage">The immutable Keycloak base image used for the local proof.</param>
/// <param name="Platform">The validated platform for the theme registration.</param>
/// <param name="TemplateBaselineDigest">The optional reviewed upstream template-baseline digest.</param>
/// <param name="DevelopmentOnlyResourcePaths">Source-relative paths excluded from packaged image evidence.</param>
internal sealed record AppSurfaceKeycloakThemeRegistrationState(
    string SourceDirectory,
    AppSurfaceKeycloakThemeManifest Manifest,
    AppSurfaceKeycloakImageReference BaseImage,
    string Platform,
    string? TemplateBaselineDigest,
    IReadOnlySet<string> DevelopmentOnlyResourcePaths)
{
    /// <summary>The Keycloak image's theme directory prefix, including its trailing slash.</summary>
    internal const string ContainerDirectoryPrefix = "/opt/keycloak/themes/";

    /// <summary>Gets the container destination for the validated theme's source mount.</summary>
    internal string ContainerDirectory => GetContainerDirectory(Manifest.ThemeName);

    /// <summary>Gets the container directory for a validated theme name, without a trailing slash.</summary>
    internal static string GetContainerDirectory(string themeName) => ContainerDirectoryPrefix + themeName;

    /// <summary>Projects the public evidence from the same image and manifest used by the adapter.</summary>
    internal AppSurfaceKeycloakThemeRegistration Registration =>
        new(Manifest.ThemeName, BaseImage.Value, Platform, Manifest.Digest, TemplateBaselineDigest);
}
