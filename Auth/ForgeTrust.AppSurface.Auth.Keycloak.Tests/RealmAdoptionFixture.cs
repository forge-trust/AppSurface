using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

/// <summary>Independent synthetic legacy configuration shared by the scripted and real-server tests.</summary>
internal static class RealmAdoptionFixture
{
    internal const string OwnerKey = "appsurface.issue888.managed";
    internal const string Owner = "generic-feasibility";
    internal const string SubjectAttribute = "skoolit_app_user_id";
    internal const string Origin = "http://127.0.0.1:19423";
    internal const string Callback = Origin + "/signin-oidc";
    internal const string Logout = Origin + "/signout-callback-oidc";
    internal const string RealmPath = "admin/realms/migration";
    internal const string Providers = RealmPath + "/identity-provider/instances";
    internal const string ClientQuery = RealmPath + "/clients?clientId=existing-web";

    internal static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    internal static RealmReconcileCredentials Bind(string admin, string client, string broker) =>
        new("proof-admin", admin, client)
        {
            BrokerSecrets = ImmutableDictionary<string, string>.Empty.Add("google", broker)
        };

    internal static RealmReconcileDesired Desired(Uri origin) => new(
        "migration", "existing-web", new Uri(origin, "realms/migration").AbsoluteUri, true, false,
        [Callback], [Logout], [Origin],
        [new("skoolit app user id", "appsurface.subject_id", "", UserAttribute: SubjectAttribute),
         new("skoolit identity provider alias", "identity_provider", "", SessionNote: "identity_provider")],
        [new("google", true, "google", "fixture-client") { DisplayName = "Fixture Google" }], [], []);

    internal static JsonObject Realm() => new()
    {
        ["realm"] = "migration",
        ["enabled"] = true,
        ["registrationAllowed"] = false,
        ["sslRequired"] = "external",
        ["displayName"] = "Existing realm"
    };

    internal static JsonObject Client() => new()
    {
        ["clientId"] = "existing-web",
        ["enabled"] = true,
        ["publicClient"] = false,
        ["protocol"] = "openid-connect",
        ["clientAuthenticatorType"] = "client-secret",
        ["standardFlowEnabled"] = true,
        ["implicitFlowEnabled"] = false,
        ["directAccessGrantsEnabled"] = false,
        ["serviceAccountsEnabled"] = false,
        ["redirectUris"] = new JsonArray(Callback),
        ["webOrigins"] = new JsonArray(Origin),
        ["attributes"] = new JsonObject { ["post.logout.redirect.uris"] = Logout, ["unrelated"] = "keep" }
    };

    internal static JsonObject Mapper(bool session) => new()
    {
        ["name"] = session ? "skoolit identity provider alias" : "skoolit app user id",
        ["protocol"] = "openid-connect",
        ["protocolMapper"] = session ? "oidc-usersessionmodel-note-mapper" : "oidc-usermodel-attribute-mapper",
        ["config"] = new JsonObject
        {
            ["claim.name"] = session ? "identity_provider" : "appsurface.subject_id",
            [session ? "user.session.note" : "user.attribute"] = session ? "identity_provider" : SubjectAttribute,
            ["jsonType.label"] = "String",
            ["id.token.claim"] = "true",
            ["access.token.claim"] = "true",
            ["userinfo.token.claim"] = "true"
        }
    };

    internal static JsonObject Google() => new()
    {
        ["alias"] = "google",
        ["providerId"] = "google",
        ["displayName"] = "Fixture Google",
        ["enabled"] = true,
        ["trustEmail"] = false,
        ["storeToken"] = false,
        ["linkOnly"] = false,
        ["config"] = new JsonObject
        {
            ["clientId"] = "fixture-client",
            ["defaultScope"] = "openid profile email",
            ["syncMode"] = "IMPORT"
        }
    };
}
