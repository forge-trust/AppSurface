using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using static ForgeTrust.AppSurface.Auth.Keycloak.Tests.RealmAdoptionFixture;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

/// <summary>Stateful synthetic Admin API with explicit fault points before and after a transfer.</summary>
internal class SyntheticRealm : HttpMessageHandler
{
    private readonly RealmReconcileDesired declaration;
    private readonly RealmReconcileCredentials credentials;
    private string RealmRoute => "admin/realms/" + declaration.Realm;
    private string ProviderRoute => RealmRoute + "/identity-provider/instances";
    private string Models => RealmRoute + "/clients/client-id/protocol-mappers/models";

    /// <summary>Mutable synthetic data only. Credentials are rebound separately after a cold restore.</summary>
    internal JsonObject Data { get; }
    internal JsonObject CurrentRealm => Data["realm"]!.AsObject();
    internal JsonObject ClientData => Data["client"]!.AsObject();
    internal JsonArray Mappers => Data["mappers"]!.AsArray();
    internal JsonArray Brokers => Data["brokers"]!.AsArray();
    internal readonly List<string> Writes = [];
    internal string? ClientSecret;
    internal int Requests { get; private set; }
    internal int RejectAt { get; init; }
    internal int UncertainAt { get; init; }
    internal bool Applied { get; init; }
    internal Action<int>? AfterPut { get; set; }

    internal SyntheticRealm(RealmReconcileDesired declaration, RealmReconcileCredentials credentials,
        JsonObject? restored = null)
    {
        this.declaration = declaration;
        this.credentials = credentials;
        ClientSecret = credentials.ClientSecret;
        if (restored is not null)
        {
            Data = restored;
            return;
        }

        Data = new JsonObject
        {
            ["realm"] = Realm(),
            ["client"] = Client(),
            ["mappers"] = new JsonArray(Mapper(false), Mapper(true)),
            ["brokers"] = new JsonArray(RealmAdoptionFixture.Google())
        };
        CurrentRealm["id"] = "realm-id";
        ClientData["id"] = "client-id";
        Mappers[0]!["id"] = "attribute-id";
        Mappers[1]!["id"] = "session-id";
        Mappers[0]!["consentRequired"] = false;
        Mappers[0]!["config"]!["introspection.token.claim"] = "true";
        Brokers[0]!["internalId"] = "broker-id";
        Brokers[0]!["config"]!["clientSecret"] = "**********";
    }

    internal bool Stopped { get; private set; }

    internal HttpClient Connect() => new(this, disposeHandler: false)
    {
        BaseAddress = new Uri(new Uri(declaration.Authority), "/")
    };

    protected override void Dispose(bool disposing)
    {
        Stopped = true;
        base.Dispose(disposing);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Stopped, this);
        Requests++;
        var path = request.RequestUri!.PathAndQuery.TrimStart('/');
        if (path == "realms/master/protocol/openid-connect/token" && request.Method == HttpMethod.Post)
            return Json(new JsonObject { ["access_token"] = NewSecret() });
        if (request.Method == HttpMethod.Get) return Read(path);

        Writes.Add(path);
        if (path == ProviderRoute + "/google" && request.Method == HttpMethod.Delete)
        {
            Brokers.Clear();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (Writes.Count == RejectAt) return new HttpResponseMessage(HttpStatusCode.BadRequest);
        var uncertain = Writes.Count == UncertainAt;
        if (uncertain && !Applied) throw new HttpRequestException();
        if (request.Method != HttpMethod.Put) throw new InvalidOperationException();
        var patch = (await request.Content!.ReadFromJsonAsync<JsonObject>(token))!;
        Apply(path, patch);
        AfterPut?.Invoke(Writes.Count);
        if (uncertain) throw new HttpRequestException();
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private HttpResponseMessage Read(string path)
    {
        var oidc = "realms/" + declaration.Realm;
        return path switch
        {
            _ when path == RealmRoute => Json(CurrentRealm),
            _ when path == RealmRoute + "/clients?clientId=" + declaration.ClientId => Json(new JsonArray(ClientData.DeepClone())),
            _ when path == RealmRoute + "/clients/client-id/client-secret" => Json(new JsonObject { ["value"] = ClientSecret }),
            _ when path == Models => Json(Mappers),
            _ when path == ProviderRoute => Json(Brokers),
            _ when path == oidc + "/.well-known/openid-configuration" =>
                Json(new JsonObject { ["issuer"] = declaration.Authority }),
            _ when path.StartsWith(oidc + "/protocol/openid-connect/auth?", StringComparison.Ordinal) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("kc-form-login") },
            _ => throw new InvalidOperationException()
        };
    }

    private void Apply(string path, JsonObject patch)
    {
        if (path == Models + "/attribute-id") Mappers[0] = patch;
        else if (path == Models + "/session-id") Mappers[1] = patch;
        else if (path == ProviderRoute + "/google")
        {
            if (patch["config"]!["clientSecret"]!.GetValue<string>() != credentials.BrokerSecrets!["google"])
                throw new InvalidOperationException();
            patch["config"]!["clientSecret"] = "**********";
            if (!patch.ContainsKey("internalId")) patch["internalId"] = Brokers[0]!["internalId"]!.DeepClone();
            Brokers[0] = patch;
        }
        else throw new InvalidOperationException();
    }

    private static HttpResponseMessage Json(JsonNode value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(value.ToJsonString()) };
}
