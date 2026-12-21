using System.Text.RegularExpressions;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>
/// Represents an immutable container image reference used to prove a Keycloak login theme.
/// </summary>
/// <remarks>
/// Theme verification is meaningful only when it is associated with a concrete Keycloak image. This type requires a
/// registry, tag, and SHA-256 digest so a moving tag cannot silently change the template baseline beneath a theme.
/// </remarks>
public sealed class AppSurfaceKeycloakImageReference
{
    private const string DigestMarker = "@sha256:";
    private static readonly Regex RegistryLabelPattern = new("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant);
    private static readonly Regex RepositoryPattern = new("^[a-z0-9]+(?:[._-][a-z0-9]+)*(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)*$", RegexOptions.CultureInvariant);
    private static readonly Regex TagPattern = new("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant);

    private AppSurfaceKeycloakImageReference(string registry, string image, string tag, string sha256)
    {
        Registry = registry;
        Image = image;
        Tag = tag;
        Sha256 = sha256;
    }

    /// <summary>
    /// Gets the container registry, including an optional port.
    /// </summary>
    public string Registry { get; }

    /// <summary>
    /// Gets the slash-separated repository name without the registry.
    /// </summary>
    public string Image { get; }

    /// <summary>
    /// Gets the immutable-reference tag retained for human-readable evidence.
    /// </summary>
    public string Tag { get; }

    /// <summary>
    /// Gets the lowercase hexadecimal SHA-256 image digest without the <c>sha256:</c> prefix.
    /// </summary>
    public string Sha256 { get; }

    /// <summary>
    /// Gets the canonical registry, image, tag, and digest reference.
    /// </summary>
    public string Value => $"{Registry}/{Image}:{Tag}{DigestMarker}{Sha256}";

    /// <summary>Gets the registry, repository, and digest used for image identity comparisons.</summary>
    internal string RepositoryDigest => FormatRepositoryDigest(Registry, Image, Sha256);

    /// <summary>
    /// Parses a fully-qualified immutable container image reference.
    /// </summary>
    /// <param name="value">A reference in <c>registry/repository:tag@sha256:&lt;64 lowercase hex characters&gt;</c> form.</param>
    /// <returns>The parsed image reference.</returns>
    /// <exception cref="AppSurfaceKeycloakException">The image reference is incomplete or non-deterministic.</exception>
    public static AppSurfaceKeycloakImageReference Parse(string value)
    {
        var parts = ParseParts(value, requireTag: true);
        return new AppSurfaceKeycloakImageReference(parts.Registry, parts.Image, parts.Tag, parts.Sha256);
    }

    /// <summary>Parses a tagged or digest-only reference and returns its repository and digest.</summary>
    internal static string ParseRepositoryDigest(string? value)
    {
        var parts = ParseParts(value, requireTag: false);
        return FormatRepositoryDigest(parts.Registry, parts.Image, parts.Sha256);
    }

    private static string FormatRepositoryDigest(string registry, string image, string sha256) =>
        $"{registry}/{image}{DigestMarker}{sha256}";

    /// <summary>Checks that a Docker image name is followed by a single lowercase SHA-256 digest.</summary>
    /// <remarks>Supervised launch preserves the supplied Docker name and delegates its resolution to Docker.</remarks>
    internal static bool HasPinnedDigest(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)))
            return false;

        var marker = FindDigestMarker(value);
        return marker >= 0 && IsSha256Digest(value.AsSpan(marker + DigestMarker.Length));
    }

    private static int FindDigestMarker(string value)
    {
        var marker = value.IndexOf(DigestMarker, StringComparison.Ordinal);
        return marker > 0 && value.IndexOf(DigestMarker, marker + DigestMarker.Length, StringComparison.Ordinal) < 0
            ? marker
            : -1;
    }

    /// <summary>Identifies a bare platform manifest used only by the internal local inspection handoff.</summary>
    internal static bool IsLocalManifest(string? value) =>
        value is not null && value.StartsWith("sha256:", StringComparison.Ordinal) && IsSha256Digest(value.AsSpan(7));

    private static bool IsSha256Digest(ReadOnlySpan<char> digest)
    {
        if (digest.Length != 64) return false;
        foreach (var character in digest)
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    private static (string Registry, string Image, string Tag, string Sha256) ParseParts(string? value, bool requireTag)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsWhiteSpace))
            throw Invalid("image reference cannot be blank or contain whitespace.");

        var digestIndex = FindDigestMarker(value);
        if (digestIndex < 0)
            throw Invalid("image reference must include exactly one @sha256 digest marker.");

        var repositoryAndTag = value[..digestIndex];
        var sha256 = value[(digestIndex + DigestMarker.Length)..];
        if (!IsSha256Digest(sha256))
            throw Invalid("image digest must contain 64 lowercase hexadecimal characters.");

        var firstSlash = repositoryAndTag.IndexOf('/', StringComparison.Ordinal);
        var lastSlash = repositoryAndTag.LastIndexOf('/');
        var tagSeparator = repositoryAndTag.LastIndexOf(':');
        var hasTag = tagSeparator > lastSlash;
        if (firstSlash <= 0 || (requireTag && !hasTag) || (hasTag && tagSeparator == repositoryAndTag.Length - 1))
        {
            throw Invalid("image reference must include registry, repository, and tag before its digest.");
        }

        var registry = repositoryAndTag[..firstSlash];
        var repositoryEnd = hasTag ? tagSeparator : repositoryAndTag.Length;
        var image = repositoryAndTag[(firstSlash + 1)..repositoryEnd];
        var tag = hasTag ? repositoryAndTag[(tagSeparator + 1)..] : string.Empty;
        if (!IsValidRegistry(registry) || !RepositoryPattern.IsMatch(image) || (hasTag && !TagPattern.IsMatch(tag)))
        {
            throw Invalid("image registry, repository, or tag contains unsupported characters.");
        }

        return (registry, image, tag, sha256);
    }

    /// <inheritdoc />
    public override string ToString() => Value;

    private static bool IsValidRegistry(string registry)
    {
        var separator = registry.LastIndexOf(':');
        var host = separator < 0 ? registry : registry[..separator];
        if (string.IsNullOrEmpty(host) || host.Length > 253 || host.Split('.').Any(label => !RegistryLabelPattern.IsMatch(label)))
        {
            return false;
        }

        if (separator < 0)
        {
            return true;
        }

        var portText = registry[(separator + 1)..];
        return portText.Length > 0
            && portText.All(char.IsAsciiDigit)
            && int.TryParse(portText, out var port)
            && port is > 0 and <= 65_535;
    }

    private static AppSurfaceKeycloakException Invalid(string detail) =>
        new(
            AppSurfaceKeycloakDiagnosticCodes.InvalidThemeConfiguration,
            $"Problem: the AppSurface Keycloak login theme image reference is invalid. Cause: {detail} Fix: use registry/repository:tag@sha256:<64 lowercase hex characters>. Docs: Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md#theme-quickstart. Code: {AppSurfaceKeycloakDiagnosticCodes.InvalidThemeConfiguration}.");
}
