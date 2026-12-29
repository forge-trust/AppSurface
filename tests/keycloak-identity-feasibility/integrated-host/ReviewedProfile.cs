using ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Independent, nonsecret declaration for the initial synthetic handoff on ports 8443 and 8081.
/// Only this public data is shared between the offline AppHost check and the test operator.</summary>
internal static class ReviewedProfile
{
    /// <summary>Keep the order of origins and callbacks. It affects the worker's declaration digest.
    /// Port changes after migration require a new declaration review.</summary>
    internal static KeycloakDesiredConfiguration Initial()
    {
        string[] origins =
        [
            "http://localhost:8081", "http://127.0.0.1:8081",
            "http://localhost:5000", "http://127.0.0.1:5000",
            "http://localhost:5055", "http://127.0.0.1:5055",
            "https://app-dev.getskoolit.com"
        ];
        return new("skoolit", "skoolit-web", new("https://localhost:8443/realms/skoolit"),
            KeycloakClientMode.Confidential,
            [.. origins.Select(origin => new Uri(origin + "/signin-oidc"))],
            [.. origins.Select(origin => new Uri(origin + "/signout-callback-oidc"))],
            [.. origins.Select(origin => new Uri(origin))],
            [new("skoolit app user id", "appsurface.subject_id", UserAttribute: "skoolit_app_user_id"),
                new("skoolit identity provider alias", "identity_provider", SessionNote: "identity_provider")],
            [new("google", "synthetic-proof-client")], [], [])
        {
            TransportOrigin = new("https://localhost:8443"),
            ApprovedHttpsOrigins = [new("https://app-dev.getskoolit.com"), new("https://auth-dev.getskoolit.com")],
            LoginThemeName = "harbor"
        };
    }
}
