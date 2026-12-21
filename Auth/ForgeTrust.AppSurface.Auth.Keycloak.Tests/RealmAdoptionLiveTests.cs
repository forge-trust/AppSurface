using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Testing;
using static ForgeTrust.AppSurface.Auth.Keycloak.Tests.RealmAdoptionFixture;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

// protects: same-volume ownership transition with independently provisioned identities and unmanaged configuration.
// fails_when: ordinary startup claims either legacy mapper, or migration changes identities or unrelated state.
// no_claim: the isolated local server does not exercise a consumer, the Aspire lease, or a real Google account.
public sealed class RealmAdoptionLiveTests
{
    private sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("APPSURFACE_ADOPTION_ROOT") is null)
                Skip = "Requires the isolated run-realm-adoption.py driver.";
        }
    }

    [LiveFact]
    public async Task ExistingRealmSurvivesMigration()
    {
        var root = Environment.GetEnvironmentVariable("APPSURFACE_ADOPTION_ROOT")!;
        var phase = Environment.GetEnvironmentVariable("APPSURFACE_ADOPTION_PHASE");
        var inputs = await ReceiveInputsAsync(root);
        var origin = new Uri($"https://localhost:{inputs["port"]!.GetValue<int>()}/");
        var certificate = TestPathUtils.PathUnder(root, "server.crt");
        var credentials = Bind(inputs["adminPassword"]!.GetValue<string>(), inputs["clientSecret"]!.GetValue<string>(),
            inputs["brokerSecret"]!.GetValue<string>());
        var desired = Desired(origin);
        using var admin = Connect(origin, certificate);
        await AuthenticateAsync(admin, credentials);
        var snapshot = TestPathUtils.PathUnder(root, "baseline.json");
        if (phase == "fresh-google")
        {
            using var http = Connect(origin, certificate);
            await VerifyFreshGoogleAsync(root, admin, http, desired, credentials);
        }
        else if (phase == "prime")
        {
            await PrimeAsync(admin, credentials, inputs["userPassword"]!.GetValue<string>());
            var baseline = await ObserveAsync(admin, owned: false);
            await File.WriteAllTextAsync(snapshot, baseline.ToJsonString());
        }
        else
        {
            var baseline = JsonNode.Parse(await File.ReadAllTextAsync(snapshot))!.AsObject();
            using var http = Connect(origin, certificate);
            if (phase == "collisions")
            {
                await VerifyCollisionsAsync(http, desired, credentials);
                Assert.True(JsonNode.DeepEquals(baseline, await ObserveAsync(admin, owned: false)));
            }
            else if (phase is "adopt" or "restart")
            {
                Assert.True(JsonNode.DeepEquals(baseline, await ObserveAsync(admin, owned: phase == "restart")));
                if (phase == "adopt")
                    await AdoptAsync(http, desired, credentials, baseline);

                using var browser = Connect(origin, certificate, cookies: true);
                await VerifyStartupAsync(http, admin, browser, desired, credentials, baseline,
                    inputs["userPassword"]!.GetValue<string>());
            }
            else
            {
                throw new InvalidOperationException("Unexpected driver phase.");
            }
        }
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(root, phase + ".passed"), "passed");
    }

    /// <summary>Receives credentials only from the driver's single-use private socket.</summary>
    private static async Task<JsonObject> ReceiveInputsAsync(string root)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var path = TestPathUtils.PathUnder(root, "in.sock");
        var endpoint = new UnixDomainSocketEndPoint(Path.GetRelativePath(Environment.CurrentDirectory, path));
        await socket.ConnectAsync(endpoint, deadline.Token);
        await using var stream = new NetworkStream(socket);
        return (await JsonNode.ParseAsync(stream, cancellationToken: deadline.Token))!.AsObject();
    }

    // Control for #956. A new realm has neither managed nor legacy resources and receives no adoption plan.
    private static async Task VerifyFreshGoogleAsync(string root, HttpClient admin, HttpClient http,
        RealmReconcileDesired desired, RealmReconcileCredentials credentials)
    {
        var fresh = desired with
        {
            Mappers = [],
            Brokers = [new("google", true, "google", "synthetic-proof-client")]
        };
        using var missing = await admin.GetAsync(RealmPath);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);
        var result = await RealmReconciler.ReconcileAsync(http, fresh, credentials, CancellationToken.None);
        var listed = (await admin.GetFromJsonAsync<JsonArray>(Providers))!.Single()!.AsObject();
        var direct = (await admin.GetFromJsonAsync<JsonObject>(Providers + "/google"))!;
        Assert.Equal(listed["internalId"]!.GetValue<string>(), direct["internalId"]!.GetValue<string>());
        var summary = new[] { result.Code, result.Stage, Shape(listed), Shape(direct) };
        await File.WriteAllLinesAsync(TestPathUtils.PathUnder(root, "google-shape.txt"), summary);
        Assert.Equal(Owner, listed["config"]![OwnerKey]!.GetValue<string>());
        Assert.Equal(Owner, direct["config"]![OwnerKey]!.GetValue<string>());
        Assert.Equal("canonical,absent,absent,absent,absent", Shape(listed));
        Assert.Equal(Shape(listed), Shape(direct));
        Assert.True(result.Ready);
        Assert.NotNull(result.DesiredDeclarationSha256);
        Assert.Equal("ConfigurationObservedProviderUnverified", result.ProviderAssurance);
        var before = await ConfigurationAsync(admin);
        var repeat = await RealmReconciler.ReconcileAsync(http, fresh, credentials, CancellationToken.None);
        Assert.True(repeat.Ready);
        Assert.Equal(result.DesiredDeclarationSha256, repeat.DesiredDeclarationSha256);
        Assert.Equal(1, repeat.Writes);
        Assert.True(JsonNode.DeepEquals(before, await ConfigurationAsync(admin)));

        static string Shape(JsonObject provider)
        {
            var config = provider["config"]!.AsObject();
            var keys = new[] { "issuer", "authorizationUrl", "tokenUrl", "userInfoUrl", "logoutUrl" };
            return string.Join(",", keys.Select(key =>
            {
                if (!config.TryGetPropertyValue(key, out var value)) return "absent";
                if (value is null) return "null";
                return key == "issuer" && value.GetValue<string>() == "https://accounts.google.com"
                    ? "canonical" : "override";
            }));
        }
    }

    private static async Task VerifyCollisionsAsync(HttpClient http, RealmReconcileDesired desired,
        RealmReconcileCredentials credentials)
    {
        foreach (var mapper in desired.Mappers)
        {
            var result = await RealmReconciler.ReconcileAsync(http, desired with { Mappers = [mapper] },
                credentials, CancellationToken.None);
            Assert.Equal("UnmanagedCollision", result.Code);
            Assert.Equal("mapper-reconcile", result.Stage);
            Assert.Equal(0, result.Writes);
        }
        var broker = await RealmReconciler.ReconcileAsync(http, desired with { Mappers = [] },
            credentials, CancellationToken.None);
        Assert.Equal("UnmanagedCollision", broker.Code);
        Assert.Equal("broker-reconcile", broker.Stage);
        Assert.Equal(0, broker.Writes);
    }

    private static async Task AdoptAsync(HttpClient http, RealmReconcileDesired desired,
        RealmReconcileCredentials credentials, JsonObject baseline)
    {
        var plan = new RealmAdoptionPlan(desired, baseline["realm"]!.GetValue<string>(),
            baseline["client"]!.GetValue<string>(),
            [.. desired.Mappers.Select(m => new RealmAdoptionTarget(m.Name, baseline[m.Name]!.GetValue<string>()))],
            [new("google", baseline["google"]!.GetValue<string>())]);
        // Even a single conflicting broker field must stop all transfers.
        var incompatible = desired with { Brokers = [desired.Brokers[0] with { ClientId = "different-client" }] };
        var rejected = await RealmReconciler.AdoptAsync(http, plan with { Reviewed = incompatible },
            credentials, CancellationToken.None);
        Assert.Equal("AdoptionMismatch", rejected.Code);
        Assert.Equal(0, rejected.Writes);

        var preview = await RealmReconciler.PreflightAdoptionAsync(http, plan, credentials, CancellationToken.None);
        Assert.Equal("AdoptionPreflightPassed", preview.Code);
        Assert.Equal(0, preview.Writes);
        var adopted = await RealmReconciler.AdoptAsync(http, plan, credentials, CancellationToken.None);
        Assert.True(adopted.Ready, $"Adoption failure {adopted.Code} at {adopted.Stage} after {adopted.Writes} writes");
        Assert.Equal(3, adopted.Writes);
        Assert.Equal("ConfigurationObservedProviderUnverified", adopted.ProviderAssurance);
    }

    private static async Task VerifyStartupAsync(HttpClient http, HttpClient admin, HttpClient browser,
        RealmReconcileDesired desired, RealmReconcileCredentials credentials, JsonObject baseline, string password)
    {
        var transferred = await ConfigurationAsync(admin);
        var ready = await RealmReconciler.ReconcileAsync(http, desired, credentials, CancellationToken.None);
        Assert.Equal("Ready", ready.Code);
        Assert.Equal(1, ready.Writes);
        Assert.Equal("ConfigurationObservedProviderUnverified", ready.ProviderAssurance);
        Assert.True(JsonNode.DeepEquals(baseline, await ObserveAsync(admin, owned: true)));
        var before = await ConfigurationAsync(admin);
        Assert.True(JsonNode.DeepEquals(transferred, before));
        var alpha = baseline["alpha"]!.GetValue<string>();
        await Assert.ThrowsAsync<InvalidDataException>(() => SeedAsync(admin, alpha, "subject-beta"));
        await SeedAsync(admin, alpha, "subject-alpha");
        Assert.True(JsonNode.DeepEquals(before, await ConfigurationAsync(admin)));
        await RealmAdoptionLogin.VerifyAsync(browser, password,
            credentials.ClientSecret!, alpha);
        Assert.True(JsonNode.DeepEquals(baseline, await ObserveAsync(admin, owned: true)));
    }

    private static HttpClient Connect(Uri origin, string certificate, bool cookies = false)
    {
        var http = KeycloakPinnedCertificate.CreateHttpClient(certificate, TimeSpan.FromSeconds(10), cookies);
        http.BaseAddress = origin;
        return http;
    }

    private static async Task AuthenticateAsync(HttpClient http, RealmReconcileCredentials credentials)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = "admin-cli",
            ["username"] = credentials.AdminUsername,
            ["password"] = credentials.AdminPassword
        });
        using var response = await http.PostAsync("realms/master/protocol/openid-connect/token", form);
        response.EnsureSuccessStatusCode();
        var access = (await response.Content.ReadFromJsonAsync<JsonObject>())!["access_token"]!.GetValue<string>();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
    }

    private static async Task CreateAsync(HttpClient admin, string path, JsonObject data)
    {
        using var reply = await admin.PostAsJsonAsync(path, data);
        reply.EnsureSuccessStatusCode();
    }

    private static async Task<JsonObject> ExistingClientAsync(HttpClient admin) =>
        (await admin.GetFromJsonAsync<JsonArray>(ClientQuery))!.Single()!.AsObject();

    private static async Task PrimeAsync(HttpClient admin, RealmReconcileCredentials credentials, string password)
    {
        await CreateAsync(admin, "admin/realms", Realm());
        var client = Client();
        client["secret"] = credentials.ClientSecret;
        await CreateAsync(admin, RealmPath + "/clients", client);
        var id = (await ExistingClientAsync(admin))["id"]!.GetValue<string>();
        var path = $"{RealmPath}/clients/{id}/protocol-mappers/models";
        await CreateAsync(admin, path, Mapper(false));
        await CreateAsync(admin, path, Mapper(true));
        var unrelated = Mapper(false);
        unrelated["name"] = "unrelated";
        unrelated["config"]!["claim.name"] = "extra";
        unrelated["config"]!["user.attribute"] = "firstName";
        await CreateAsync(admin, path, unrelated);
        var google = Google();
        google["config"]!["clientSecret"] = credentials.BrokerSecrets!["google"];
        await CreateAsync(admin, Providers, google);

        var profile = (await admin.GetFromJsonAsync<JsonObject>(RealmPath + "/users/profile"))!;
        profile["attributes"]!.AsArray().Add(new JsonObject
        {
            ["name"] = SubjectAttribute,
            ["multivalued"] = false,
            ["permissions"] = new JsonObject { ["view"] = new JsonArray("admin"), ["edit"] = new JsonArray("admin") }
        });
        profile["attributes"]!.AsArray().Add(new JsonObject
        {
            ["name"] = "fixture_seed",
            ["multivalued"] = false,
            ["permissions"] = new JsonObject { ["view"] = new JsonArray("admin"), ["edit"] = new JsonArray("admin") }
        });
        using var updated = await admin.PutAsJsonAsync(RealmPath + "/users/profile", profile);
        updated.EnsureSuccessStatusCode();
        foreach (var name in new[] { "alpha", "beta" })
        {
            await CreateAsync(admin, RealmPath + "/users", new JsonObject
            {
                ["username"] = name,
                ["enabled"] = true,
                ["emailVerified"] = true,
                ["firstName"] = "Fixture",
                ["lastName"] = name,
                ["email"] = name + "@example.invalid",
                ["attributes"] = new JsonObject { [SubjectAttribute] = new JsonArray("subject-" + name) },
                ["credentials"] = new JsonArray(new JsonObject
                {
                    ["type"] = "password",
                    ["value"] = password,
                    ["temporary"] = false
                })
            });
        }
    }

    // A required host seed may annotate an existing identity, never bind a different subject or replace a user.
    private static async Task SeedAsync(HttpClient admin, string userId, string expectedSubject)
    {
        var path = RealmPath + "/users/" + userId;
        var user = (await admin.GetFromJsonAsync<JsonObject>(path))!;
        var attributes = user["attributes"]!.AsObject();
        if (user["id"]!.GetValue<string>() != userId || user["username"]!.GetValue<string>() != "alpha"
            || !JsonNode.DeepEquals(new JsonArray(expectedSubject), attributes[SubjectAttribute]))
            throw new InvalidDataException("Fixture identity changed.");
        if (attributes["fixture_seed"] is null)
        {
            attributes["fixture_seed"] = new JsonArray("complete");
            using var reply = await admin.PutAsJsonAsync(path, user);
            reply.EnsureSuccessStatusCode();
        }
        var observed = (await admin.GetFromJsonAsync<JsonObject>(path))!;
        Assert.True(JsonNode.DeepEquals(new JsonArray("complete"), observed["attributes"]!["fixture_seed"]));
    }

    private static async Task<JsonArray> ConfigurationAsync(HttpClient admin)
    {
        var client = await ExistingClientAsync(admin);
        return
        [
            await admin.GetFromJsonAsync<JsonObject>(RealmPath), client.DeepClone(),
            await admin.GetFromJsonAsync<JsonArray>($"{RealmPath}/clients/{client["id"]}/protocol-mappers/models"),
            await admin.GetFromJsonAsync<JsonArray>(Providers)
        ];
    }

    // Persist only synthetic identifiers. Check the remaining state in memory.
    private static async Task<JsonObject> ObserveAsync(HttpClient admin, bool owned)
    {
        var realm = (await admin.GetFromJsonAsync<JsonObject>(RealmPath))!;
        var client = await ExistingClientAsync(admin);
        Assert.Equal("Existing realm", realm["displayName"]!.GetValue<string>());
        Assert.Equal("keep", client["attributes"]!["unrelated"]!.GetValue<string>());
        Assert.Equal(Logout, client["attributes"]!["post.logout.redirect.uris"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(new JsonArray(Callback), client["redirectUris"]));
        Assert.True(JsonNode.DeepEquals(new JsonArray(Origin), client["webOrigins"]));
        var ids = new JsonObject { ["realm"] = realm["id"]!.DeepClone(), ["client"] = client["id"]!.DeepClone() };
        var mappers = (await admin.GetFromJsonAsync<JsonArray>(
            $"{RealmPath}/clients/{client["id"]}/protocol-mappers/models"))!;
        Assert.Equal(3, mappers.Count);
        foreach (var name in new[] { "skoolit app user id", "skoolit identity provider alias", "unrelated" })
        {
            var mapper = mappers.Single(item => item!["name"]!.GetValue<string>() == name)!;
            ids[name] = mapper["id"]!.DeepClone();
            Assert.Equal(owned && name != "unrelated" ? Owner : null, mapper["config"]![OwnerKey]?.GetValue<string>());
            if (name == "unrelated")
                Assert.Equal("extra", mapper["config"]!["claim.name"]!.GetValue<string>());
        }
        var google = (await admin.GetFromJsonAsync<JsonArray>(Providers))!.Single()!;
        Assert.Equal("https://accounts.google.com", google["config"]!["issuer"]?.GetValue<string>());
        var direct = (await admin.GetFromJsonAsync<JsonObject>(Providers + "/google"))!;
        Assert.Equal("https://accounts.google.com", direct["config"]!["issuer"]?.GetValue<string>());
        ids["google"] = google["internalId"]!.DeepClone();
        Assert.Equal(owned ? Owner : null, google["config"]![OwnerKey]?.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(google, direct));
        var users = (await admin.GetFromJsonAsync<JsonArray>(RealmPath + "/users"))!;
        Assert.Equal(2, users.Count);
        foreach (var name in new[] { "alpha", "beta" })
        {
            var user = users.Single(item => item!["username"]!.GetValue<string>() == name)!;
            ids[name] = user["id"]!.DeepClone();
            Assert.True(user["enabled"]!.GetValue<bool>());
            Assert.True(JsonNode.DeepEquals(new JsonArray("subject-" + name), user["attributes"]![SubjectAttribute]));
        }
        return ids;
    }
}
