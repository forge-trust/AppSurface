namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Defines the URI shapes shared by Keycloak declaration validation and the Aspire adapter.</summary>
/// <remarks>Callers apply their own origin allowlists, callback paths, and configured port checks.</remarks>
internal static class KeycloakEndpointPolicy
{
    /// <summary>Checks the supported web-origin shape before projecting away URI components.</summary>
    /// <param name="uri">The original, unprojected URI supplied for a web origin.</param>
    /// <returns>Whether the URI is an absolute HTTPS or loopback HTTP origin without a wildcard.</returns>
    internal static bool IsWebOrigin(Uri? uri) => uri is { IsAbsoluteUri: true }
        && !uri.OriginalString.Contains('*')
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
        && HasOriginShape(uri);

    /// <summary>Checks the origin shape required by the reconciliation worker's administrator transport.</summary>
    /// <param name="uri">The absolute transport URI.</param>
    /// <returns>Whether the URI is a loopback HTTPS origin.</returns>
    internal static bool IsLoopbackHttpsOrigin(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsLoopback && HasOriginShape(uri);

    /// <summary>Checks the shape used by the external HTTPS origin allowlist.</summary>
    /// <param name="uri">The configured origin URI.</param>
    /// <returns>Whether the URI is an absolute HTTPS origin on the default port.</returns>
    internal static bool IsDefaultPortHttpsOrigin(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && HasOriginShape(uri);

    /// <summary>Checks the absolute HTTPS issuer path for a realm and rejects credentials, queries, and fragments.</summary>
    /// <param name="issuer">The configured issuer URI.</param>
    /// <param name="realm">The exact realm name expected in the issuer path.</param>
    /// <returns>Whether the issuer has the expected shape for that realm.</returns>
    internal static bool HasHttpsRealmIssuerShape(Uri issuer, string realm) =>
        issuer.IsAbsoluteUri && issuer.Scheme == Uri.UriSchemeHttps && issuer.UserInfo.Length == 0
        && issuer.Query.Length == 0 && issuer.Fragment.Length == 0 && issuer.AbsolutePath == "/realms/" + realm;

    private static bool HasOriginShape(Uri uri) =>
        uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;
}
