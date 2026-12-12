using System.Text.Json.Serialization;

/// <summary>The receipt written by the supervised seed and checked by the isolated web fixture.</summary>
internal sealed record SeedReceipt(
    [property: JsonPropertyName("createdOrPreserved")] bool CreatedOrPreserved,
    [property: JsonPropertyName("expectedSubject")] string? ExpectedSubject,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("expectedRunId")] string ExpectedRunId,
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("clientId")] string ClientId,
    [property: JsonPropertyName("realm")] string Realm,
    [property: JsonPropertyName("issuer")] string Issuer,
    [property: JsonPropertyName("expectedAppSubject")] string? ExpectedAppSubject)
{
    // The web fixture derives roles from validated OIDC claims.
    [JsonPropertyName("roles")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenReading)]
    public string[] Roles { get; init; } = [];
}

/// <summary>Identifies the supervised Keycloak replay fixtures.</summary>
internal enum SupervisedFixture
{
    Sample,
    Neutral,
    Skoolit,
}

/// <summary>The realm, client, callbacks, and projected subject for a supervised fixture.</summary>
internal sealed record SupervisedFixtureProfile(
    SupervisedFixture Kind,
    string Realm,
    string ClientId,
    string CallbackPath = "/signin-oidc",
    string SignedOutCallbackPath = "/signout-callback-oidc",
    bool IsPublicClient = false,
    string? ApplicationSubject = null);

/// <summary>Defines the profiles and logical issuers used by the AppHost, seed, and web fixtures.</summary>
internal static class SupervisedFixtureIdentity
{
    private const string TunnelAuthorityHost = "auth-dev.getskoolit.com";

    private static readonly SupervisedFixtureProfile[] Profiles =
    [
        new(SupervisedFixture.Sample, "sample", "sample-web"),
        new(SupervisedFixture.Neutral, "appsurface-dev", "appsurface-web",
            "/signin-appsurface-oidc", "/signout-callback-appsurface-oidc", IsPublicClient: true),
        new(SupervisedFixture.Skoolit, "skoolit", "skoolit-web", ApplicationSubject: "skoolit-proof-app-user"),
    ];

    /// <summary>The synthetic user written by the seed and accepted by the web fixture.</summary>
    internal const string Username = "seeded-user";

    /// <summary>The approved tunnel origin for the logical Keycloak issuer.</summary>
    internal const string TunnelAuthorityOrigin = "https://" + TunnelAuthorityHost;

    /// <summary>The approved tunnel origin for the web fixture.</summary>
    internal const string TunnelWebOrigin = "https://app-dev.getskoolit.com";

    /// <summary>Gets the profile selected by the AppHost replay scenario.</summary>
    internal static SupervisedFixtureProfile GetProfile(SupervisedFixture fixture) =>
        Array.Find(Profiles, profile => profile.Kind == fixture) ?? throw new ArgumentOutOfRangeException(nameof(fixture));

    /// <summary>Resolves a declared realm and client pair or rejects an unknown pair.</summary>
    internal static SupervisedFixtureProfile Resolve(string realm, string clientId) =>
        Array.Find(Profiles, profile => profile.Realm == realm && profile.ClientId == clientId)
        ?? throw new InvalidDataException();

    /// <summary>Checks the loopback logical issuer for the configured Keycloak port and realm.</summary>
    internal static bool IsLocalIssuer(string authority, int port, string realm) =>
        ReadRealmIssuer(authority, realm) is { } uri
        && uri.Host is "localhost" or "127.0.0.1" && uri.Port == port;

    /// <summary>Checks the approved tunnel issuer for a fixture that supports tunnel replay.</summary>
    internal static bool IsPublicIssuer(string authority, SupervisedFixtureProfile fixture) =>
        fixture.Kind is SupervisedFixture.Neutral or SupervisedFixture.Skoolit
        && ReadRealmIssuer(authority, fixture.Realm) is { } uri
        && uri.Host == TunnelAuthorityHost && uri.IsDefaultPort;

    private static Uri? ReadRealmIssuer(string authority, string realm) =>
        Uri.TryCreate(authority, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.AbsolutePath == "/realms/" + realm
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri
            : null;
}
