namespace ForgeTrust.AppSurface.ReleaseContracts;

/// <summary>Resolves integrity for a Docs fence module against the verified files of its mounted exact archive.</summary>
public static class DocFenceArchiveModule
{
    /// <summary>The selector for a build-owned Docs fence module script.</summary>
    public const string Selector = "script[type=module][data-appsurfacedocs-fence-provider][data-appsurfacedocs-fence-asset]";

    /// <summary>The script attribute containing the compiled fence provider identifier.</summary>
    public const string ProviderAttribute = "data-appsurfacedocs-fence-provider";

    /// <summary>The script attribute containing the compiled module asset identifier.</summary>
    public const string AssetAttribute = "data-appsurfacedocs-fence-asset";

    /// <summary>Identifies the reserved archive path shape for a compiled Docs fence module.</summary>
    /// <param name="member">An archive-root-relative path using slash separators.</param>
    /// <returns>Whether the member ends in <c>_fence-assets/{provider}/{asset}.js</c> with safe identifiers.</returns>
    public static bool IsModulePath(string member)
    {
        var segments = member.Split('/');
        return segments.Length >= 3
               && string.Equals(segments[^3], "_fence-assets", StringComparison.Ordinal)
               && IsIdentifier(segments[^2], 64)
               && segments[^1].EndsWith(".js", StringComparison.Ordinal)
               && IsIdentifier(segments[^1][..^3], 128);
    }

    /// <summary>Returns the browser SHA-256 integrity value for a manifest-covered module in the same mount.</summary>
    /// <param name="source">The final root-relative script URL after archive mount rebasing.</param>
    /// <param name="mount">The archive mount URL prefix, including any application path base.</param>
    /// <param name="providerId">The provider marker emitted by the Docs renderer.</param>
    /// <param name="assetId">The module marker emitted by the Docs renderer.</param>
    /// <param name="getVerifiedSha256">Looks up a slash-separated member in this exact archive's verified inventory.</param>
    /// <returns>The value to apply to script integrity and its CSP source, or null when the module cannot be bound.</returns>
    public static string? GetIntegrity(
        string? source,
        string mount,
        string? providerId,
        string? assetId,
        Func<string, string?> getVerifiedSha256)
    {
        var prefix = mount.TrimEnd('/') + "/";
        if (source is null
            || !source.StartsWith(prefix, StringComparison.Ordinal)
            || !IsIdentifier(providerId, 64)
            || !IsIdentifier(assetId, 128))
        {
            return null;
        }

        var member = source[prefix.Length..];
        var modulePath = $"_fence-assets/{providerId}/{assetId}.js";
        if ((!string.Equals(member, modulePath, StringComparison.Ordinal)
             && !member.EndsWith("/" + modulePath, StringComparison.Ordinal))
            || member.IndexOfAny(['\\', '%', '?', '#']) >= 0
            || member.Split('/').Any(segment => segment is "" or "." or ".."))
        {
            return null;
        }

        var digest = getVerifiedSha256(member);
        return digest is { Length: 64 } && digest.All(Uri.IsHexDigit)
            ? "sha256-" + Convert.ToBase64String(Convert.FromHexString(digest))
            : null;
    }

    private static bool IsIdentifier(string? value, int maximumLength) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= maximumLength
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
