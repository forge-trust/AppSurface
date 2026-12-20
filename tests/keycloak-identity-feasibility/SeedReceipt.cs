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

/// <summary>The public identity and transport fields consumed by both the seed and web fixtures.</summary>
internal abstract class SupervisedFixtureConfiguration
{
    /// <summary>The declared logical realm issuer.</summary>
    public string? Authority { get; init; }
    /// <summary>The declared client identifier.</summary>
    public string? ClientId { get; init; }
    /// <summary>The declared realm name.</summary>
    public string? Realm { get; init; }
    /// <summary>The expected owner run identifier.</summary>
    public string? ExpectedRunId { get; init; }
    /// <summary>The local Keycloak transport host, which must be localhost.</summary>
    public string? KeycloakHost { get; init; }
    /// <summary>The port used for the local Keycloak transport.</summary>
    public int KeycloakPort { get; init; }
    /// <summary>The staged path to the expected Keycloak TLS certificate.</summary>
    public string? CertificatePath { get; init; }

    /// <summary>Qualifies the run, loopback destination, and declared fixture profile.</summary>
    /// <remarks>Each workload checks the logical issuer and its own configuration before accessing the runtime.</remarks>
    /// <exception cref="InvalidDataException">A required field, transport setting, or profile is invalid.</exception>
    internal SupervisedFixtureRunIdentity ReadIdentity()
    {
        if (string.IsNullOrWhiteSpace(Authority) || string.IsNullOrWhiteSpace(CertificatePath)
            || string.IsNullOrWhiteSpace(Realm) || string.IsNullOrWhiteSpace(ClientId)
            || ExpectedRunId is not { } runId || !Guid.TryParseExact(runId, "N", out _)
            || KeycloakHost != "localhost" || KeycloakPort is < 1024 or > 65535)
            throw new InvalidDataException();

        return new(Authority, runId, KeycloakPort, CertificatePath, SupervisedFixtureIdentity.Resolve(Realm, ClientId));
    }
}

/// <summary>The common fields after qualification by the fixture configuration reader.</summary>
/// <param name="Authority">The declared issuer text, subject to the workload's issuer checks.</param>
/// <param name="RunId">The exact run identifier used to bind fixture inputs and receipts.</param>
/// <param name="KeycloakPort">The port of the loopback Keycloak transport.</param>
/// <param name="CertificatePath">The declared path to the pinned certificate.</param>
/// <param name="Profile">The profile selected by the validated realm and client pair.</param>
internal sealed record SupervisedFixtureRunIdentity(
    string Authority, string RunId, int KeycloakPort, string CertificatePath, SupervisedFixtureProfile Profile);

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

    /// <summary>The Keycloak user attribute populated by the seed and mapped by the Skoolit AppHost.</summary>
    internal const string SkoolitApplicationSubjectAttribute = "skoolit_app_user_id";

    /// <summary>The claim namespace used for the projected application subject.</summary>
    internal const string ApplicationSubjectClaimNamespace = "appsurface";

    /// <summary>The subject field within the application claim namespace.</summary>
    internal const string ApplicationSubjectClaimProperty = "subject_id";

    /// <summary>The dotted claim name declared by the Keycloak mapper and accepted by the web fixture.</summary>
    internal const string ApplicationSubjectClaim = ApplicationSubjectClaimNamespace + "." + ApplicationSubjectClaimProperty;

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
