using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using static ForgeTrust.AppSurface.Auth.Keycloak.Tests.RealmAdoptionFixture;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

// protects: deliberate transfers for exact, reviewed identities with complete readback before any mutation.
// fails_when: names alone confer authority, drift permits partial takeover or uncertain writes are repeated.
// no_claim: scripted Admin API responses cannot prove server persistence or Google credential validity.
public sealed partial class RealmAdoptionTests
{
    private static readonly Uri OriginUri = new("https://localhost:8443/");
    private static readonly RealmReconcileDesired Declaration = Desired(OriginUri);
    private static readonly RealmReconcileCredentials Credentials = Bind(NewSecret(), NewSecret(), NewSecret());

    private static readonly RealmAdoptionPlan Plan = new(Declaration, "realm-id", "client-id",
        [new(Declaration.Mappers[0].Name, "attribute-id"), new(Declaration.Mappers[1].Name, "session-id")],
        [new("google", "broker-id")]);

    [Fact]
    public async Task PreviewIsReadOnlyAndDoesNotIssueReadiness()
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var preview = await RealmReconciler.PreflightAdoptionAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.Equal("AdoptionPreflightPassed", preview.Code);
        Assert.False(preview.Ready);
        Assert.Null(preview.DesiredDeclarationSha256);
        Assert.Empty(server.Writes);
        server.Brokers[0]!["trustEmail"] = true;
        var apply = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.Equal("AdoptionMismatch", apply.Code);
        Assert.Empty(server.Writes);
    }

    [Theory]
    [InlineData("realm-id")]
    [InlineData("realm-name")]
    [InlineData("realm-policy")]
    [InlineData("client-id")]
    [InlineData("client-name")]
    [InlineData("redirect")]
    [InlineData("logout")]
    [InlineData("origins")]
    [InlineData("client-secret")]
    [InlineData("mapper-id")]
    [InlineData("mapper-type")]
    [InlineData("mapper-source")]
    [InlineData("mapper-extra")]
    [InlineData("mapper-owner")]
    [InlineData("mapper-null-owner")]
    [InlineData("mapper-absent")]
    [InlineData("broker-id")]
    [InlineData("broker-provider")]
    [InlineData("broker-alias")]
    [InlineData("broker-config")]
    [InlineData("broker-owner")]
    [InlineData("broker-disabled")]
    [InlineData("broker-hidden")]
    [InlineData("broker-missing-secret")]
    [InlineData("broker-blank-secret")]
    [InlineData("broker-secret-type")]
    [InlineData("broker-wrong-secret")]
    [InlineData("broker-absent")]
    public async Task DriftAnywhereBlocksEveryWrite(string change)
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var mapper = server.Mappers[1]!;
        var broker = server.Brokers[0]!;
        switch (change)
        {
            case "realm-id": server.CurrentRealm["id"] = "replacement"; break;
            case "realm-name": server.CurrentRealm["realm"] = "other"; break;
            case "realm-policy": server.CurrentRealm["registrationAllowed"] = true; break;
            case "client-id": server.ClientData["id"] = "replacement"; break;
            case "client-name": server.ClientData["clientId"] = "other"; break;
            case "redirect": server.ClientData["redirectUris"]!.AsArray().Add("*"); break;
            case "logout": server.ClientData["attributes"]!["post.logout.redirect.uris"] = "+"; break;
            case "origins": server.ClientData["webOrigins"] = new JsonArray("*"); break;
            case "client-secret": server.ClientSecret = NewSecret(); break;
            case "mapper-id": mapper["id"] = "replacement"; break;
            case "mapper-type": mapper["protocolMapper"] = "oidc-hardcoded-claim-mapper"; break;
            case "mapper-source": mapper["config"]!["user.session.note"] = "other"; break;
            case "mapper-extra": mapper["config"]!["multivalued"] = "true"; break;
            case "mapper-owner": mapper["config"]![OwnerKey] = "foreign"; break;
            case "mapper-null-owner": mapper["config"]![OwnerKey] = null; break;
            case "mapper-absent": server.Mappers.RemoveAt(1); break;
            case "broker-id": broker["internalId"] = "replacement"; break;
            case "broker-provider": broker["providerId"] = "oidc"; break;
            case "broker-alias": broker["alias"] = "other"; break;
            case "broker-config": broker["config"]!["authorizationUrl"] = "https://example.invalid"; break;
            case "broker-owner": broker["config"]![OwnerKey] = "foreign"; break;
            case "broker-disabled": broker["enabled"] = false; break;
            case "broker-hidden": broker["hideOnLogin"] = true; break;
            case "broker-missing-secret": broker["config"]!.AsObject().Remove("clientSecret"); break;
            case "broker-blank-secret": broker["config"]!["clientSecret"] = " \t"; break;
            case "broker-secret-type": broker["config"]!["clientSecret"] = true; break;
            case "broker-wrong-secret": broker["config"]!["clientSecret"] = NewSecret(); break;
            case "broker-absent": server.Brokers.Clear(); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        var result = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.Equal("AdoptionMismatch", result.Code);
        Assert.Equal("None", result.Effect);
        Assert.Empty(server.Writes);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task DuplicateLookupOrIdIsAmbiguous(bool mapper, bool sameName)
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var nodes = mapper ? server.Mappers : server.Brokers;
        var duplicate = nodes[0]!.DeepClone();
        var key = sameName ? (mapper ? "id" : "internalId") : (mapper ? "name" : "alias");
        duplicate[key] = "other";
        nodes.Add(duplicate);
        var result = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.Equal("AmbiguousIdentity", result.Code);
        Assert.Empty(server.Writes);
    }

    [Theory]
    [InlineData("missing-target")]
    [InlineData("wrong-order")]
    [InlineData("duplicate-id")]
    [InlineData("blank-realm")]
    [InlineData("blank-client")]
    [InlineData("unsafe-id")]
    [InlineData("removal")]
    [InlineData("downgrade")]
    [InlineData("hardcoded")]
    [InlineData("two-attributes")]
    [InlineData("two-notes")]
    [InlineData("public")]
    [InlineData("master")]
    [InlineData("mapper-removal")]
    [InlineData("disabled-oidc")]
    [InlineData("two-providers")]
    [InlineData("default-list")]
    [InlineData("null-target")]
    [InlineData("empty")]
    public async Task InvalidAuthorizationCannotReachTransport(string variant)
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var plan = variant switch
        {
            "missing-target" => Plan with { Brokers = [] },
            "wrong-order" => Plan with { Mappers = [Plan.Mappers[1], Plan.Mappers[0]] },
            "duplicate-id" => Plan with { Mappers = [Plan.Mappers[0], Plan.Mappers[1] with { InternalId = "attribute-id" }] },
            "blank-realm" => Plan with { RealmId = "" },
            "blank-client" => Plan with { ClientInternalId = " " },
            "unsafe-id" => Plan with { Brokers = [new("google", "..")] },
            "removal" => Plan with { Reviewed = Declaration with { RemoveBrokers = ["other"] } },
            "downgrade" => Plan with { Reviewed = Declaration with { AllowPublicDowngrade = true } },
            "hardcoded" => Plan with { Reviewed = Declaration with { Mappers = [new("x", "x", "x")] } },
            "two-attributes" => Plan with
            {
                Reviewed = Declaration with
                {
                    Mappers = [Declaration.Mappers[0], Declaration.Mappers[0] with { Name = "second" }]
                }
            },
            "two-notes" => Plan with
            {
                Reviewed = Declaration with
                {
                    Mappers = [Declaration.Mappers[1], Declaration.Mappers[1] with { Name = "second" }]
                }
            },
            "public" => Plan with { Reviewed = Declaration with { Confidential = false } },
            "master" => Plan with
            {
                Reviewed = Declaration with
                {
                    Realm = "master",
                    Authority = "https://localhost:8443/realms/master"
                }
            },
            "mapper-removal" => Plan with { Reviewed = Declaration with { RemoveMappers = ["other"] } },
            "disabled-oidc" => Plan with { Reviewed = Declaration with { Brokers = [new("google", false)] } },
            "two-providers" => Plan with
            {
                Reviewed = Declaration with
                {
                    Brokers = [Declaration.Brokers[0], new("disabled", false)]
                }
            },
            "default-list" => Plan with { Mappers = default },
            "null-target" => Plan with { Brokers = [null!] },
            "empty" => Plan with { Reviewed = Declaration with { Mappers = [], Brokers = [] }, Mappers = [], Brokers = [] },
            _ => throw new ArgumentOutOfRangeException(nameof(variant))
        };
        var credentials = variant switch
        {
            "empty" or "disabled-oidc" => Credentials with { BrokerSecrets = null },
            "public" => Credentials with { ClientSecret = null },
            _ => Credentials
        };
        var result = await RealmReconciler.AdoptAsync(http, plan, credentials, CancellationToken.None);
        Assert.Equal("InvalidAdoptionPlan", result.Code);
        Assert.Equal(0, server.Requests);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task DotSegmentRealmFailsDeclarationValidationBeforeAnyRequest(string realm)
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var desired = Declaration with { Realm = realm, Authority = $"https://localhost:8443/realms/{realm}" };
        var plan = Plan with { Reviewed = desired };

        Assert.False(RealmReconcileDeclaration.TrySerializeDeclaration(desired, out _));
        var preview = await RealmReconciler.PreflightAdoptionAsync(http, plan, Credentials, CancellationToken.None);
        var apply = await RealmReconciler.AdoptAsync(http, plan, Credentials, CancellationToken.None);
        Assert.Equal("InvalidConfiguration", preview.Code);
        Assert.Equal("InvalidConfiguration", apply.Code);
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task ReviewedBrokerIdAllowsUnderscoresAtTheLengthLimitWithoutTruncation()
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var id = new string('a', 127) + "_";
        server.Brokers[0]!["internalId"] = id;
        var oversized = Plan with { Brokers = [new("google", id + "x")] };
        var rejected = await RealmReconciler.AdoptAsync(http, oversized, Credentials, CancellationToken.None);
        Assert.Equal("InvalidAdoptionPlan", rejected.Code);
        Assert.Equal(0, server.Requests);

        var exact = Plan with { Brokers = [new("google", id)] };
        var adopted = await RealmReconciler.AdoptAsync(http, exact, Credentials, CancellationToken.None);
        Assert.True(adopted.Ready);
        Assert.Equal(3, adopted.Writes);
        Assert.Equal(id, server.Brokers[0]!["internalId"]!.GetValue<string>());
    }

    [Fact]
    public async Task PartialRejectionCanResumeOnlyAtTheOriginalIdentities()
    {
        using var server = new LegacyRealm { RejectAt = 3 };
        using var http = server.Connect();
        var partial = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.Equal("WriteRejected", partial.Code);
        Assert.Equal(3, partial.Writes);
        Assert.Equal("InspectBeforeRetry", partial.Recovery);
        Assert.Equal("Observed", partial.Effect);
        Assert.Null(partial.DesiredDeclarationSha256);
        server.Mappers[0]!["id"] = "replacement";
        var rejected = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.Equal("AdoptionMismatch", rejected.Code);
        Assert.Equal(0, rejected.Writes);
        server.Mappers[0]!["id"] = "attribute-id";
        var resumed = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.True(resumed.Ready);
        Assert.Equal(2, resumed.Writes);
        Assert.Equal("ConfigurationObservedProviderUnverified", resumed.ProviderAssurance);
        var repeat = await RealmReconciler.ReconcileAsync(http, Declaration, Credentials, CancellationToken.None);
        Assert.True(repeat.Ready);
        Assert.Equal(1, repeat.Writes);
        Assert.Equal(resumed.DesiredDeclarationSha256, repeat.DesiredDeclarationSha256);
    }

    [Theory]
    [InlineData(1, false, "UnknownWriteOutcome")]
    [InlineData(2, true, "Ready")]
    [InlineData(1, true, "UnknownWriteOutcome")]
    [InlineData(2, false, "UnknownWriteOutcome")]
    public async Task UncertainPutRequiresExactObservationAndNeverRetries(int at, bool applied, string code)
    {
        using var server = new LegacyRealm { UncertainAt = at, Applied = applied };
        using var http = server.Connect();
        var result = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.Equal(code, result.Code);
        Assert.Equal(1, result.UnknownWrites);
        Assert.Equal(0, result.Retries);
        if (!result.Ready)
        {
            Assert.Equal(at, server.Writes.Count);
            Assert.Equal("InspectBeforeRetry", result.Recovery);
            Assert.Equal("Unknown", result.Effect);
            var resume = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
            Assert.True(resume.Ready);
            Assert.Equal(3, resume.Writes);
        }
    }

    [Theory]
    [InlineData("issuer", "null")]
    [InlineData("issuer", "true")]
    [InlineData("issuer", "1")]
    [InlineData("issuer", "[]")]
    [InlineData("issuer", "{}")]
    [InlineData("issuer", "\"\"")]
    [InlineData("issuer", "\" \"")]
    [InlineData("issuer", "\"accounts.google.com\"")]
    [InlineData("issuer", "\"http://accounts.google.com\"")]
    [InlineData("issuer", "\"https://ACCOUNTS.google.com\"")]
    [InlineData("issuer", "\"HTTPS://accounts.google.com\"")]
    [InlineData("issuer", "\"https://accounts.google.com/\"")]
    [InlineData("issuer", "\"https://accounts.google.com \"")]
    [InlineData("issuer", "\"https://accounts.google.com:443\"")]
    [InlineData("issuer", "\"https://accounts.google.com.invalid\"")]
    [InlineData("issuer", "\"https://accounts.google.com@other.invalid\"")]
    [InlineData("issuer", "\"https://accounts.gоogle.com\"")] // Cyrillic o
    [InlineData("issuer", "\"https://unapproved.invalid\"")]
    [InlineData("authorizationUrl", "\"https://accounts.google.com\"")]
    [InlineData("tokenUrl", "\"https://accounts.google.com\"")]
    [InlineData("userInfoUrl", "\"https://accounts.google.com\"")]
    [InlineData("logoutUrl", "\"https://accounts.google.com\"")]
    [InlineData("authorizationUrl", "null")]
    [InlineData("tokenUrl", "null")]
    [InlineData("userInfoUrl", "null")]
    [InlineData("logoutUrl", "null")]
    public async Task InvalidGoogleReadbackBlocksAdoptionAndOrdinaryReadiness(string key, string json)
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        void InjectOverride() => server.Brokers[0]!["config"]![key] = JsonNode.Parse(json);
        InjectOverride();
        var rejected = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.Equal("AdoptionMismatch", rejected.Code);
        Assert.Empty(server.Writes);

        server.Brokers[0]!["config"]![OwnerKey] = Owner;
        server.AfterPut = _ =>
        {
            Assert.False(server.Brokers[0]!["config"]!.AsObject().ContainsKey(key));
            InjectOverride();
        };
        var result = await RealmReconciler.ReconcileAsync(http, Declaration with { Mappers = [] },
            Credentials, CancellationToken.None);
        Assert.Equal("ReadbackMismatch", result.Code);
        Assert.False(result.Ready);
        Assert.Null(result.DesiredDeclarationSha256);
        Assert.Single(server.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactGoogleIssuerOrOmissionPermitsAdoptionAndOrdinaryReadback(bool canonical)
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        if (canonical)
        {
            server.Brokers[0]!["config"]!["issuer"] = "https://accounts.google.com";
            server.AfterPut = _ => server.Brokers[0]!["config"]!["issuer"] = "https://accounts.google.com";
        }
        var adopted = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.True(adopted.Ready);
        Assert.Equal(3, adopted.Writes);
        var before = server.Brokers.DeepClone();
        var repeat = await RealmReconciler.ReconcileAsync(http, Declaration, Credentials, CancellationToken.None);
        Assert.True(repeat.Ready);
        Assert.Equal(1, repeat.Writes);
        Assert.Equal("ConfigurationObservedProviderUnverified", repeat.ProviderAssurance);
        Assert.True(JsonNode.DeepEquals(before, server.Brokers));
    }

    [Theory]
    [InlineData("https://accounts.google.com", 1)]
    [InlineData("https://accounts.google.com/", 2)]
    public async Task UncertainOrdinaryWriteChecksIssuerBeforeConfirmation(string issued, int writes)
    {
        using var server = new LegacyRealm { UncertainAt = 1, Applied = true };
        using var http = server.Connect();
        server.Brokers[0]!["config"]![OwnerKey] = Owner;
        server.AfterPut = count =>
        {
            var config = server.Brokers[0]!["config"]!;
            config["clientSecret"] = Credentials.BrokerSecrets!["google"];
            if (count == 1) config["issuer"] = issued;
        };
        var result = await RealmReconciler.ReconcileAsync(http, Declaration with { Mappers = [] },
            Credentials, CancellationToken.None);
        Assert.True(result.Ready);
        Assert.Equal(writes, result.Writes);
        Assert.Equal(writes - 1, result.Retries);
        Assert.Equal(1, result.UnknownWrites);
    }

    [Fact]
    public async Task BrokerOnlyTransferPreservesExplicitReviewedDefaults()
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var broker = server.Brokers[0]!;
        broker["types"] = new JsonArray();
        broker["firstBrokerLoginFlowAlias"] = "first broker login";
        broker["addReadTokenRoleOnCreate"] = false;
        broker["hideOnLogin"] = false;
        broker["authenticateByDefault"] = false;
        var expected = broker.DeepClone();
        expected["config"]![OwnerKey] = Owner;
        var plan = Plan with { Reviewed = Declaration with { Mappers = [] }, Mappers = [] };
        var adopted = await RealmReconciler.AdoptAsync(http, plan, Credentials, CancellationToken.None);
        Assert.True(adopted.Ready);
        Assert.Single(server.Writes);
        Assert.True(JsonNode.DeepEquals(expected, server.Brokers[0]));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task BrokerAliasCannotResolveToAnAncestorPath(string alias)
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var plan = Plan with
        {
            Reviewed = Declaration with { Brokers = [Declaration.Brokers[0] with { Alias = alias }] },
            Brokers = [new(alias, "broker-id")]
        };
        var credentials = Credentials with
        {
            BrokerSecrets = Credentials.BrokerSecrets!.Clear().Add(alias, NewSecret())
        };
        var result = await RealmReconciler.AdoptAsync(http, plan, credentials, CancellationToken.None);
        Assert.Equal("InvalidAdoptionPlan", result.Code);
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task LostAcknowledgementOfReadableMatchingGoogleBindingCanBeConfirmed()
    {
        using var server = new LegacyRealm { UncertainAt = 1, Applied = true };
        server.AfterPut = count =>
        {
            if (count == 1) server.Brokers[0]!["config"]!["clientSecret"] = Credentials.BrokerSecrets!["google"];
        };
        using var http = server.Connect();
        var result = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.True(result.Ready);
        Assert.Equal(1, result.UnknownWrites);
        Assert.Equal(0, result.Retries);
        Assert.Equal("ConfigurationObservedProviderUnverified", result.ProviderAssurance);
    }

    [Fact]
    public async Task UnrequestedBrokerIsUntouchedAndUnownedRemovalStillFails()
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var mappersOnly = Declaration with { Brokers = [] };
        var plan = Plan with { Reviewed = mappersOnly, Brokers = [] };
        var credentials = Credentials with { BrokerSecrets = null };
        var adopted = await RealmReconciler.AdoptAsync(http, plan, credentials, CancellationToken.None);
        Assert.Equal("Ready", adopted.Code);
        Assert.Equal(2, adopted.Writes);
        Assert.Equal("NotRequested", adopted.ProviderAssurance);
        Assert.False(server.Brokers[0]!["config"]!.AsObject().ContainsKey(OwnerKey));
        var removal = await RealmReconciler.ReconcileAsync(http, mappersOnly with { RemoveBrokers = ["google"] },
            credentials, CancellationToken.None);
        Assert.Equal("UnmanagedCollision", removal.Code);
        Assert.Equal(0, removal.Writes);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("masked-google")]
    [InlineData("masked-client")]
    public async Task InvalidCredentialFailsBeforeAuthentication(string variant)
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var credentials = variant switch
        {
            "missing" => Credentials with { BrokerSecrets = null },
            "masked-google" => Credentials with { BrokerSecrets = Credentials.BrokerSecrets!.SetItem("google", "*****") },
            "masked-client" => Credentials with { ClientSecret = "*****" },
            _ => throw new ArgumentOutOfRangeException(nameof(variant))
        };
        var result = await RealmReconciler.AdoptAsync(http, Plan, credentials, CancellationToken.None);
        Assert.Equal("InvalidBinding", result.Code);
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task BrokerRemovalRequiresSeparateOrdinaryDeclarationAfterTransfer()
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var adopted = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.True(adopted.Ready);
        var removal = Declaration with { Brokers = [], RemoveBrokers = ["google"] };
        var removed = await RealmReconciler.ReconcileAsync(http, removal, Credentials with { BrokerSecrets = null },
            CancellationToken.None);
        Assert.True(removed.Ready);
        Assert.Equal(1, removed.Writes);
        Assert.Empty(server.Brokers);
        Assert.Equal(2, server.Mappers.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task UnmarkedNamesRemainCollisions(int index)
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var desired = Declaration with { Mappers = index == 2 ? [] : [Declaration.Mappers[index]] };
        var result = await RealmReconciler.ReconcileAsync(http, desired, Credentials, CancellationToken.None);
        Assert.Equal("UnmanagedCollision", result.Code);
        Assert.Equal(index == 2 ? "broker-reconcile" : "mapper-reconcile", result.Stage);
        Assert.Empty(server.Writes);
    }

    [Fact]
    public async Task CancellationDuringPutKeepsUncertaintyAndReentryReadsTheAppliedMarker()
    {
        using var server = new LegacyRealm();
        server.AfterPut = count =>
        {
            if (count == 2) throw new OperationCanceledException();
        };
        using var http = server.Connect();
        var result = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.Equal("Cancelled", result.Code);
        Assert.Equal("Unknown", result.Effect);
        Assert.Equal("InspectBeforeRetry", result.Recovery);
        Assert.Equal(2, server.Writes.Count);
        var resumed = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.True(resumed.Ready);
        Assert.Equal(2, resumed.Writes);
    }

    [Fact]
    public async Task UnexpectedIssuerAfterPutBlocksMappersAndRequiresInspection()
    {
        using var server = new LegacyRealm();
        server.AfterPut = _ => server.Brokers[0]!["config"]!["issuer"] = "https://accounts.google.com/";
        using var http = server.Connect();
        var result = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.Equal("AdoptionMismatch", result.Code);
        Assert.Equal("adoption-readback", result.Stage);
        Assert.Equal("Observed", result.Effect);
        Assert.Equal("InspectBeforeRetry", result.Recovery);
        Assert.Null(result.DesiredDeclarationSha256);
        Assert.Equal(Providers + "/google", Assert.Single(server.Writes));
        Assert.All(server.Mappers, mapper => Assert.False(mapper!["config"]!.AsObject().ContainsKey(OwnerKey)));
        var retry = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.Equal("AdoptionMismatch", retry.Code);
        Assert.Equal(0, retry.Writes);
    }

    [Fact]
    public async Task UnexpectedMarkerOnNextTargetStopsThePlanAfterOnePut()
    {
        using var server = new LegacyRealm();
        server.AfterPut = _ => server.Mappers[1]!["config"]![OwnerKey] = Owner;
        using var http = server.Connect();
        var result = await RealmReconciler.AdoptAsync(http, Plan, Credentials, CancellationToken.None);
        Assert.Equal("ReadbackMismatch", result.Code);
        Assert.Single(server.Writes);
    }

    /// <summary>Stateful synthetic Admin API with explicit fault points before and after a transfer.</summary>
    private sealed class LegacyRealm : HttpMessageHandler
    {
        private const string Models = RealmPath + "/clients/client-id/protocol-mappers/models";
        internal readonly JsonObject CurrentRealm = Realm();
        internal readonly JsonObject ClientData = Client();
        internal readonly JsonArray Mappers = [Mapper(false), Mapper(true)];
        internal readonly JsonArray Brokers = [Google()];
        internal readonly List<string> Writes = [];
        internal string? ClientSecret = Credentials.ClientSecret;
        internal int Requests { get; private set; }
        internal int RejectAt { get; init; }
        internal int UncertainAt { get; init; }
        internal bool Applied { get; init; }
        internal Action<int>? AfterPut { get; set; }

        internal LegacyRealm()
        {
            CurrentRealm["id"] = "realm-id";
            ClientData["id"] = "client-id";
            Mappers[0]!["id"] = "attribute-id";
            Mappers[1]!["id"] = "session-id";
            Mappers[0]!["consentRequired"] = false;
            Mappers[0]!["config"]!["introspection.token.claim"] = "true";
            Brokers[0]!["internalId"] = "broker-id";
            Brokers[0]!["config"]!["clientSecret"] = "**********";
        }

        internal HttpClient Connect() => new(this, disposeHandler: false) { BaseAddress = OriginUri };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var path = request.RequestUri!.PathAndQuery.TrimStart('/');
            if (path == "realms/master/protocol/openid-connect/token" && request.Method == HttpMethod.Post)
                return Json(new JsonObject { ["access_token"] = NewSecret() });
            if (request.Method == HttpMethod.Get)
            {
                return path switch
                {
                    RealmPath => Json(CurrentRealm),
                    ClientQuery => Json(new JsonArray(ClientData.DeepClone())),
                    RealmPath + "/clients/client-id/client-secret" => Json(new JsonObject { ["value"] = ClientSecret }),
                    Models => Json(Mappers),
                    Providers => Json(Brokers),
                    "realms/migration/.well-known/openid-configuration" =>
                        Json(new JsonObject { ["issuer"] = Declaration.Authority }),
                    _ when path.StartsWith("realms/migration/protocol/openid-connect/auth?", StringComparison.Ordinal) =>
                        new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("kc-form-login") },
                    _ => throw new InvalidOperationException()
                };
            }
            Writes.Add(path);
            if (path == Providers + "/google" && request.Method == HttpMethod.Delete)
            {
                Brokers.Clear();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (Writes.Count == RejectAt) return new HttpResponseMessage(HttpStatusCode.BadRequest);
            var uncertain = Writes.Count == UncertainAt;
            if (uncertain && !Applied) throw new HttpRequestException();
            if (request.Method != HttpMethod.Put) throw new InvalidOperationException();
            var patch = (await request.Content!.ReadFromJsonAsync<JsonObject>(token))!;
            switch (path)
            {
                case Models + "/attribute-id": Mappers[0] = patch; break;
                case Models + "/session-id": Mappers[1] = patch; break;
                case Providers + "/google":
                    if (patch["config"]!["clientSecret"]!.GetValue<string>() != Credentials.BrokerSecrets!["google"])
                        throw new InvalidOperationException();
                    patch["config"]!["clientSecret"] = "**********";
                    if (!patch.ContainsKey("internalId")) patch["internalId"] = Brokers[0]!["internalId"]!.DeepClone();
                    Brokers[0] = patch;
                    break;
                default: throw new InvalidOperationException();
            }
            AfterPut?.Invoke(Writes.Count);
            if (uncertain) throw new HttpRequestException();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        private static HttpResponseMessage Json(JsonNode value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(value.ToJsonString()) };
    }
}
