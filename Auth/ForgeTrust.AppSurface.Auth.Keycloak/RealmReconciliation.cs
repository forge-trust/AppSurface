using System.Buffers.Text;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

// Internal coordinated-worker experiment. These names do not freeze the proposed public identity API.
internal sealed record RealmReconcileMapper(string Name, string Claim, string Value, string? UserAttribute = null, string? SessionNote = null);
internal sealed record RealmReconcileBroker(string Alias, bool Enabled, string ProviderId = "oidc", string? ClientId = null)
{
    public string? DisplayName { get; init; }
}
internal sealed record RealmReconcileDesired(string Realm, string ClientId, string Authority, bool Confidential,
    bool AllowPublicDowngrade, ImmutableArray<string> RedirectUris, ImmutableArray<string> PostLogoutRedirectUris,
    ImmutableArray<string> WebOrigins, ImmutableArray<RealmReconcileMapper> Mappers,
    ImmutableArray<RealmReconcileBroker> Brokers, ImmutableArray<string> RemoveMappers, ImmutableArray<string> RemoveBrokers)
{
    public string? TransportOrigin { get; init; }
    public ImmutableArray<string> ApprovedHttpsOrigins { get; init; } = [];
    public string? LoginThemeName { get; init; }
}
internal sealed record RealmReconcileCredentials(string AdminUsername, string AdminPassword, string? ClientSecret)
{
    public ImmutableDictionary<string, string>? BrokerSecrets { get; init; }
}
internal sealed record RealmReconcileResult(bool Ready, string Code, string Stage, int Writes, int Retries,
    int UnknownWrites, int Readbacks, string? ManagedDigest, string? RealmId, string? ClientInternalId,
    string Effect, string Recovery)
{
    public string ProviderAssurance { get; init; } = "NotRequested";
}

/// <summary>Internal finite generic reconciliation/readback core shared only with its coordinated worker.</summary>
/// <remarks>Owns declared generic fields, never application users, volume ownership or downstream readiness.</remarks>
internal static class RealmReconciler
{
    /// <summary>Validates the immutable nonsecret declaration without transport or resolving credentials.</summary>
    internal static void ValidateDesired(RealmReconcileDesired desired)
    {
        try
        {
            _ = ValidateDeclaration(desired);
        }
        catch (Exception) { throw new ArgumentException("Invalid generic realm declaration."); }
    }

    /// <summary>Validates declaration-only semantics and returns the permitted HTTPS loopback transport origin.</summary>
    private static Uri ValidateDeclaration(RealmReconcileDesired desired)
    {
        var approvedOrigins = ParseApprovedHttpsOrigins(desired.ApprovedHttpsOrigins);
        if (!Id(desired.Realm) || !Id(desired.ClientId) || !Uri.TryCreate(desired.Authority, UriKind.Absolute, out var authority)
            || !ValidAuthority(authority, desired.Realm, approvedOrigins)
            || !TryOrigin(desired.TransportOrigin ?? authority.GetLeftPart(UriPartial.Authority), out var expectedTransport)
            || !ValidOrigin(expectedTransport, true)
            || authority.IsLoopback && !SameOrigin(authority, expectedTransport)
            || desired.LoginThemeName is { } theme && !Id(theme)
            || !Values(desired.RedirectUris, 32, Endpoint) || !Values(desired.PostLogoutRedirectUris, 32, Endpoint)
            || desired.RedirectUris.Concat(desired.PostLogoutRedirectUris).Any(value => Uri.TryCreate(value, UriKind.Absolute, out var callback)
                && callback.Scheme == "https" && !callback.IsLoopback && !IsApprovedOrigin(callback, approvedOrigins))
            || !Values(desired.WebOrigins, 32, Origin)
            || desired.WebOrigins.Any(value => Uri.TryCreate(value, UriKind.Absolute, out var webOrigin)
                && !webOrigin.IsLoopback && !IsApprovedOrigin(webOrigin, approvedOrigins))
            || desired.RedirectUris.IsEmpty || desired.PostLogoutRedirectUris.IsEmpty
            || desired.Mappers.IsDefault || desired.Brokers.IsDefault || desired.RemoveMappers.IsDefault || desired.RemoveBrokers.IsDefault
            || desired.Mappers.Length > 128 || desired.Brokers.Length > KeycloakWorkerProtocol.MaximumProviderProfiles
            || desired.Mappers.Any(mapper => !MapperName(mapper.Name) || !Id(mapper.Claim) || mapper.Value is null || mapper.Value.Length > 256
                || (mapper.UserAttribute is not null && !Id(mapper.UserAttribute)) || (mapper.SessionNote is not null && !Id(mapper.SessionNote))
                || (mapper.UserAttribute is not null && mapper.SessionNote is not null))
            || desired.Brokers.Any(broker => !Id(broker.Alias) || broker.ProviderId is not ("oidc" or "google")
                || broker.DisplayName is { } display && (string.IsNullOrWhiteSpace(display) || display.Length > 128 || display.Any(char.IsControl))
                || broker.ProviderId == "oidc" && (broker.Enabled || broker.ClientId is not null)
                || broker.ProviderId == "google" && (!broker.Enabled || !ClientIdentifier(broker.ClientId)))
            || !Values(desired.RemoveMappers, 128, MapperName) || !Values(desired.RemoveBrokers, 16, Id)
            || desired.Mappers.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != desired.Mappers.Length
            || desired.Brokers.Select(x => x.Alias).Distinct(StringComparer.Ordinal).Count() != desired.Brokers.Length
            || desired.Mappers.Any(x => desired.RemoveMappers.Contains(x.Name)) || desired.Brokers.Any(x => desired.RemoveBrokers.Contains(x.Alias))
            || JsonSerializer.SerializeToUtf8Bytes(desired).Length > KeycloakWorkerProtocol.MaximumSerializedRealmDeclarationBytes)
            throw new Failure("InvalidConfiguration");

        return expectedTransport;
    }

    private static Uri[] ParseApprovedHttpsOrigins(ImmutableArray<string> values)
    {
        if (values.IsDefault || values.Length > 32)
            throw new Failure("InvalidConfiguration");

        var origins = new Uri[values.Length];
        for (var index = 0; index < values.Length; index++)
        {
            var value = values[index];
            if (!Uri.TryCreate(value, UriKind.Absolute, out var origin) || value.Contains('*')
                || !IsDefaultPortHttpsOrigin(origin) || origin.IsLoopback)
                throw new Failure("InvalidConfiguration");
            origins[index] = origin;
        }
        return origins;
    }

    private static bool Values(ImmutableArray<string> values, int maximum, Func<string, bool> valid) =>
        !values.IsDefault && values.Length <= maximum && values.All(valid) && values.Distinct(StringComparer.Ordinal).Count() == values.Length;
    private static bool Id(string? value) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static bool MapperName(string? value) => value is { Length: > 0 and <= 128 } && value == value.Trim() && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' ');
    private static bool ClientIdentifier(string? value) => value is { Length: > 0 and <= 512 } && !string.IsNullOrWhiteSpace(value) && value.All(c => !char.IsControl(c));
    private static bool TryOrigin(string value, out Uri origin) => Uri.TryCreate(value, UriKind.Absolute, out origin!) && !value.Contains('*') && ValidOrigin(origin, false);
    private static bool ValidOrigin(Uri uri, bool transport) => (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback)
        && HasOriginShape(uri)
        && (!transport || uri.Scheme == "https" && uri.IsLoopback);
    private static bool HasOriginShape(Uri uri) =>
        uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    /// <summary>Checks for an absolute HTTPS origin on the default port with no path beyond the root, credentials, query, or fragment.</summary>
    /// <remarks>Callers also apply their own allowlist and host restrictions.</remarks>
    internal static bool IsDefaultPortHttpsOrigin(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && HasOriginShape(uri);

    private static bool SameOrigin(Uri left, Uri right) => left.Scheme == right.Scheme && left.IdnHost.Equals(right.IdnHost, StringComparison.OrdinalIgnoreCase) && left.Port == right.Port;
    private static bool IsApprovedOrigin(Uri uri, Uri[] approvedOrigins) =>
        approvedOrigins.Any(origin => SameOrigin(uri, origin));
    private static bool ValidAuthority(Uri uri, string realm, Uri[] approvedOrigins) => uri.Scheme == "https" && uri.UserInfo.Length == 0
        && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.AbsolutePath == "/realms/" + realm
        && (uri.IsLoopback || IsApprovedOrigin(uri, approvedOrigins));
    private static bool Endpoint(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0
        && uri.Fragment.Length == 0 && uri.Query.Length == 0 && !value.Contains('*') && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback);
    private static bool Origin(string value) => Endpoint(value) && new Uri(value).AbsolutePath == "/";

    internal static async Task<RealmReconcileResult> ReconcileAsync(HttpClient http, RealmReconcileDesired desired,
        RealmReconcileCredentials credentials, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(KeycloakWorkerProtocol.ReconciliationTimeout);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var session = new Session(http, desired, credentials, stop.Token);
        try
        {
            session.Validate();
            return await session.RunAsync().ConfigureAwait(false);
        }
        catch (Failure error)
        {
            return session.Result(false, error.Code, error.Unknown ? "Unknown" : session.Writes == 0 ? "None" : "Observed", error.Unknown ? "InspectBeforeRetry" : "CorrectInput");
        }
        catch (OperationCanceledException)
        {
            return session.Result(false, "Cancelled", session.UnknownPending ? "Unknown" : session.Writes == 0 ? "None" : "Observed", session.UnknownPending ? "InspectBeforeRetry" : "NoRetry");
        }
        catch (Exception)
        {
            return session.Result(false, "Unexpected", session.UnknownPending ? "Unknown" : session.Writes == 0 ? "None" : "Observed", "OwnerAction");
        }
    }

    private sealed class Failure(string code, bool unknown = false) : Exception
    {
        internal string Code { get; } = code;
        internal bool Unknown { get; } = unknown;
    }

    private sealed class Session(HttpClient http, RealmReconcileDesired desired, RealmReconcileCredentials credentials, CancellationToken token)
    {
        private const string OwnerKey = "appsurface.issue888.managed";
        private const string Owner = "generic-feasibility";
        private const string ClientAuthenticatorField = "clientAuthenticatorType";
        private const string BrokerSecretField = "clientSecret";
        private const int MaximumResponseBytes = 1024 * 1024;
        private static readonly (string Key, string Value)[] DisabledBrokerEndpoints =
        [
            ("authorizationUrl", "https://provider.invalid/authorize"),
            ("tokenUrl", "https://provider.invalid/token"),
            ("userInfoUrl", "https://provider.invalid/userinfo")
        ];
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private string stage = "validation";
        private string? bearer, realmId, clientInternalId, managedDigest;
        private string Admin => "admin/realms/" + Uri.EscapeDataString(desired.Realm);
        internal int Writes { get; private set; }
        private int retries, unknownWrites, readbacks;
        internal bool UnknownPending { get; private set; }

        internal RealmReconcileResult Result(bool ready, string code, string effect, string recovery) =>
            new RealmReconcileResult(ready, code, stage, Writes, retries, unknownWrites, readbacks, managedDigest, realmId, clientInternalId, effect, recovery)
            { ProviderAssurance = ready && desired.Brokers.Any(x => x.ProviderId == "google" && x.Enabled) ? "ConfigurationObservedProviderUnverified" : "NotRequested" };

        internal void Validate()
        {
            if (http.BaseAddress is not { } address || !ValidOrigin(address, true))
                throw new Failure("InvalidConfiguration");
            var expectedTransport = ValidateDeclaration(desired);
            if (!SameOrigin(address, expectedTransport))
                throw new Failure("InvalidConfiguration");
            var googleAliases = desired.Brokers.Where(x => x.ProviderId == "google").Select(x => x.Alias).ToHashSet(StringComparer.Ordinal);
            if ((credentials.BrokerSecrets?.Keys.Any(x => !googleAliases.Contains(x)) ?? false)
                || googleAliases.Any(alias => credentials.BrokerSecrets is null || !credentials.BrokerSecrets.TryGetValue(alias, out var secret)
                    || string.IsNullOrWhiteSpace(secret) || secret.Length > KeycloakWorkerProtocol.MaximumCharacters(KeycloakWorkerInputRole.BrokerSecret)))
                throw new Failure("InvalidBinding");
            if (string.IsNullOrWhiteSpace(credentials.AdminUsername) || string.IsNullOrEmpty(credentials.AdminPassword)
                || credentials.AdminUsername.Length > KeycloakWorkerProtocol.MaximumCharacters(KeycloakWorkerInputRole.AdministratorUsername)
                || credentials.AdminPassword.Length > KeycloakWorkerProtocol.MaximumCharacters(KeycloakWorkerInputRole.AdministratorPassword)
                || desired.Confidential != !string.IsNullOrEmpty(credentials.ClientSecret)
                || credentials.ClientSecret?.Length > KeycloakWorkerProtocol.MaximumCharacters(KeycloakWorkerInputRole.ClientSecret))
                throw new Failure("InvalidBinding");
        }

        internal async Task<RealmReconcileResult> RunAsync()
        {
            token.ThrowIfCancellationRequested();
            stage = "administrator-authentication";
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "admin-cli",
                ["username"] = credentials.AdminUsername,
                ["password"] = credentials.AdminPassword
            });
            using var authentication = new HttpRequestMessage(HttpMethod.Post, "realms/master/protocol/openid-connect/token") { Content = form };
            using (var reply = await http.SendAsync(authentication, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                if (reply.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new Failure("AuthorizationDenied");
                if (!reply.IsSuccessStatusCode) throw new Failure("AuthenticationRejected");
                bearer = Text(await JsonAsync(reply).ConfigureAwait(false), "access_token");
                if (string.IsNullOrEmpty(bearer)) throw new Failure("AuthenticationRejected");
            }
            stage = "realm-reconcile";
            var realmFields = RealmFields();
            async Task<bool> ConfirmRealmWriteAsync() => ManagedFieldsMatch(await ReadAsync(Admin, true).ConfigureAwait(false), realmFields);
            var realm = await ReadAsync(Admin, true).ConfigureAwait(false);
            if (realm is null)
            {
                await WriteAsync(HttpMethod.Post, "admin/realms", realmFields, ConfirmRealmWriteAsync).ConfigureAwait(false);
                realm = await ReadAsync(Admin).ConfigureAwait(false);
            }
            realmId = realm!["id"]?.GetValue<string>();
            if (!ManagedFieldsMatch(realm, realmFields))
                await WriteAsync(HttpMethod.Put, Admin, realmFields, ConfirmRealmWriteAsync).ConfigureAwait(false);
            stage = "client-reconcile";
            var clientFields = ClientFields();
            var client = await FindClientAsync().ConfigureAwait(false);
            if (client is not null && client["publicClient"]?.GetValue<bool>() == false && !desired.Confidential && !desired.AllowPublicDowngrade)
                throw new Failure("DowngradeDenied");
            if (client is null)
            {
                await WriteAsync(HttpMethod.Post, Admin + "/clients", ClientPatch(clientFields, null),
                    () => ClientWriteConfirmedAsync(clientFields)).ConfigureAwait(false);
                client = await FindClientAsync().ConfigureAwait(false) ?? throw new Failure("ReadbackMismatch");
            }
            var selectedId = Text(client, "id") ?? throw new Failure("ReadbackMismatch");
            clientInternalId = selectedId;
            if (!ClientMatches(client, clientFields) || desired.Confidential && !await SecretMatchesAsync(selectedId).ConfigureAwait(false))
                await WriteAsync(HttpMethod.Put, Admin + "/clients/" + Uri.EscapeDataString(selectedId), ClientPatch(clientFields, client),
                    () => ClientWriteConfirmedAsync(clientFields, selectedId)).ConfigureAwait(false);
            await ReconcileMappersAsync().ConfigureAwait(false);
            await ReconcileBrokersAsync().ConfigureAwait(false);
            stage = "effective-readback";
            var verifiedRealm = await ReadAsync(Admin).ConfigureAwait(false);
            var verifiedClient = await FindClientAsync().ConfigureAwait(false);
            if (!ManagedFieldsMatch(verifiedRealm, realmFields) || Text(verifiedClient, "id") != selectedId
                || !ClientMatches(verifiedClient, clientFields) || desired.Confidential && !await SecretMatchesAsync(selectedId).ConfigureAwait(false))
                throw new Failure("ReadbackMismatch");
            await VerifyManagedAsync().ConfigureAwait(false);
            stage = "metadata-challenge";
            await VerifyChallengeAsync().ConfigureAwait(false);
            managedDigest = Hash(JsonSerializer.SerializeToUtf8Bytes(desired with { AllowPublicDowngrade = false }));
            stage = "ready";
            return Result(true, "Ready", Writes == 0 ? "None" : "Observed", "NoRetry");
        }

        /// <summary>Defines the realm settings to write and verify, leaving an undeclared theme unmanaged.</summary>
        private JsonObject RealmFields()
        {
            var fields = new JsonObject
            {
                ["realm"] = desired.Realm,
                ["enabled"] = true,
                ["registrationAllowed"] = false,
                ["sslRequired"] = "external"
            };
            if (desired.LoginThemeName is not null) fields["loginTheme"] = desired.LoginThemeName;
            return fields;
        }

        /// <summary>Defines the nonsecret client settings owned by reconciliation and checked on readback.</summary>
        private JsonObject ClientFields() => new()
        {
            ["clientId"] = desired.ClientId,
            ["enabled"] = true,
            ["publicClient"] = !desired.Confidential,
            ["protocol"] = "openid-connect",
            ["standardFlowEnabled"] = true,
            ["implicitFlowEnabled"] = false,
            ["directAccessGrantsEnabled"] = false,
            ["serviceAccountsEnabled"] = false,
            ["redirectUris"] = Array(desired.RedirectUris),
            ["webOrigins"] = Array(desired.WebOrigins),
            ["attributes"] = new JsonObject
            {
                [KeycloakPostLogoutRedirectUris.AttributeName] = KeycloakPostLogoutRedirectUris.Format(desired.PostLogoutRedirectUris)
            },
            [ClientAuthenticatorField] = "client-secret"
        };

        private JsonObject ClientPatch(JsonObject fields, JsonNode? current)
        {
            var patch = CreateManagedPatch(fields, current, "attributes");
            if (desired.Confidential) patch["secret"] = credentials.ClientSecret;
            return patch;
        }
        private static JsonArray Array(IEnumerable<string> values) => new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
        private static string? Text(JsonNode? node, string key) => node?[key]?.GetValue<string>();
        private static bool Bool(JsonNode? node, string key, bool expected) => node?[key]?.GetValue<bool>() == expected;
        // Public clients can omit the authenticator in readback even though the write includes it.
        private bool ClientMatches(JsonNode? node, JsonObject fields) =>
            ManagedFieldsMatch(node, desired.Confidential ? fields : fields.Where(field => field.Key != ClientAuthenticatorField));

        private static bool StringsMatch(JsonNode? node, JsonArray expected) => node is JsonArray array
            && array.Select(value => value!.GetValue<string>()).Order(StringComparer.Ordinal)
                .SequenceEqual(expected.Select(value => value!.GetValue<string>()).Order(StringComparer.Ordinal));
        private async Task<JsonNode?> FindClientAsync()
        {
            var clients = (await ReadAsync(Admin + "/clients?clientId=" + Uri.EscapeDataString(desired.ClientId)).ConfigureAwait(false))!.AsArray();
            if (clients.Count > 1) throw new Failure("AmbiguousIdentity");
            return clients.SingleOrDefault();
        }
        /// <summary>Checks an uncertain client write without changing the session's selected client.</summary>
        /// <remarks>An observation of a different client cannot settle an update to a known internal ID.</remarks>
        private async Task<bool> ClientWriteConfirmedAsync(JsonObject fields, string? expectedId = null)
        {
            var found = await FindClientAsync().ConfigureAwait(false);
            if (found is null) return false;
            var observedId = Text(found, "id");
            if (expectedId is not null && observedId != expectedId) throw new Failure("ReadbackMismatch");
            if (!ClientMatches(found, fields)) return false;
            if (observedId is null) throw new Failure("ReadbackMismatch");
            return !desired.Confidential || await SecretMatchesAsync(observedId).ConfigureAwait(false);
        }
        private async Task<bool> SecretMatchesAsync(string internalId)
        {
            var value = await ReadAsync(Admin + "/clients/" + Uri.EscapeDataString(internalId) + "/client-secret").ConfigureAwait(false);
            var comparison = CompareSecretReadback(Text(value, "value"), credentials.ClientSecret!, allowMaskedValue: false);
            if (comparison == SecretReadback.Unavailable) throw new Failure("CredentialReadbackUnavailable", UnknownPending);
            return comparison == SecretReadback.Match;
        }

        private enum SecretReadback { Unavailable, Match, Mismatch }

        /// <summary>Classifies missing values and endpoint-masked secrets before comparing available values in fixed time.</summary>
        private static SecretReadback CompareSecretReadback(string? actual, string expected, bool allowMaskedValue)
        {
            if (string.IsNullOrEmpty(actual) || allowMaskedValue && actual.All(c => c == '*'))
                return SecretReadback.Unavailable;
            var matches = CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(actual)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
            return matches ? SecretReadback.Match : SecretReadback.Mismatch;
        }

        private static JsonObject MapperFields(RealmReconcileMapper mapper)
        {
            var type = mapper.UserAttribute is not null ? "oidc-usermodel-attribute-mapper"
                : mapper.SessionNote is not null ? "oidc-usersessionmodel-note-mapper" : "oidc-hardcoded-claim-mapper";
            var config = new JsonObject
            {
                [OwnerKey] = Owner,
                ["claim.name"] = mapper.Claim,
                ["jsonType.label"] = "String",
                ["id.token.claim"] = "true",
                ["access.token.claim"] = "true",
                ["userinfo.token.claim"] = "true",
                // Only one source applies. Null fields must be absent on readback and are removed on write.
                ["claim.value"] = mapper.UserAttribute is null && mapper.SessionNote is null ? mapper.Value : null,
                ["user.attribute"] = mapper.UserAttribute,
                ["user.session.note"] = mapper.SessionNote
            };
            return new JsonObject { ["name"] = mapper.Name, ["protocol"] = "openid-connect", ["protocolMapper"] = type, ["config"] = config };
        }
        private static bool Owned(JsonNode? node) => Text(node?["config"], OwnerKey) == Owner;
        private static bool ManagedItemMatches(JsonNode? node, JsonObject fields) => Owned(node) && ManagedFieldsMatch(node, fields);

        private static bool ManagedFieldsMatch(JsonNode? node, IEnumerable<KeyValuePair<string, JsonNode?>> fields)
        {
            return fields.All(field => field.Value switch
            {
                null => node?[field.Key] is null,
                JsonObject section => ManagedFieldsMatch(node?[field.Key], section),
                JsonArray values => StringsMatch(node?[field.Key], values),
                JsonValue value when value.TryGetValue<bool>(out var flag) => Bool(node, field.Key, flag),
                _ => Text(node, field.Key) == field.Value.GetValue<string>()
            });
        }

        /// <summary>Merges managed fields into the current nested section while preserving unrelated entries.</summary>
        private static JsonObject CreateManagedPatch(JsonObject fields, JsonNode? current, string sectionName)
        {
            var patch = (JsonObject)fields.DeepClone();
            var section = current?[sectionName]?.DeepClone() as JsonObject ?? new JsonObject();
            foreach (var (key, value) in fields[sectionName]!.AsObject())
            {
                if (value is null)
                    section.Remove(key);
                else
                    section[key] = value.DeepClone();
            }
            patch[sectionName] = section;
            return patch;
        }

        private string MapperRoot => Admin + "/clients/" + Uri.EscapeDataString(clientInternalId!) + "/protocol-mappers/models";
        private string BrokerRoot => Admin + "/identity-provider/instances";
        private static JsonObject BrokerFields(RealmReconcileBroker broker)
        {
            var google = broker.ProviderId == "google";
            var config = new JsonObject
            {
                [OwnerKey] = Owner,
                ["clientId"] = google ? broker.ClientId : "synthetic-disabled-provider",
                ["syncMode"] = "IMPORT"
            };
            var fields = new JsonObject
            {
                ["alias"] = broker.Alias,
                ["providerId"] = broker.ProviderId,
                ["enabled"] = broker.Enabled,
                ["trustEmail"] = false,
                ["storeToken"] = false,
                ["linkOnly"] = false,
                ["config"] = config
            };
            if (google)
            {
                config["defaultScope"] = "openid profile email";
                if (broker.DisplayName is { } name)
                    fields["displayName"] = name;
            }
            else
            {
                foreach (var (key, value) in DisabledBrokerEndpoints)
                    config[key] = value;
            }
            return fields;
        }

        private bool BrokerMatches(JsonNode? node, RealmReconcileBroker broker, JsonObject fields) =>
            ManagedItemMatches(node, fields)
                && (broker.ProviderId != "google" || CompareGoogleSecretReadback(node, broker) != SecretReadback.Mismatch);

        private bool GoogleSecretMatches(JsonNode? node, RealmReconcileBroker broker)
        {
            var comparison = CompareGoogleSecretReadback(node, broker);
            if (comparison == SecretReadback.Unavailable) throw new Failure("UnknownWriteOutcome", true);
            return comparison == SecretReadback.Match;
        }

        private SecretReadback CompareGoogleSecretReadback(JsonNode? node, RealmReconcileBroker broker) =>
            CompareSecretReadback(Text(node?["config"], BrokerSecretField), credentials.BrokerSecrets![broker.Alias], allowMaskedValue: true);

        /// <summary>Rejects malformed credential readback on an otherwise matching Google broker before reassertion.</summary>
        private static void ValidateExistingGoogleSecretShape(JsonNode? node)
        {
            var secret = node?["config"]?[BrokerSecretField];
            if (secret is not null && (secret is not JsonValue value || !value.TryGetValue<string>(out _)))
                throw new InvalidDataException("Existing Google credential readback must be a string.");
        }

        private static JsonNode? Find(JsonArray nodes, string key, string value)
        {
            var matching = nodes.Where(node => Text(node, key) == value).ToArray();
            if (matching.Length > 1) throw new Failure("AmbiguousIdentity");
            return matching.SingleOrDefault();
        }

        /// <summary>Confirms an uncertain managed write or establishes that it may be retried.</summary>
        /// <remarks>For a create, only observed absence permits a repeat. For an update, readback must still name
        /// the same package-owned address before an unapplied update may be retried.</remarks>
        private static bool ConfirmManagedWrite(JsonNode? observed, JsonObject fields, string addressKey,
            string? expectedAddress, Func<JsonNode, bool>? confirmCredential = null)
        {
            if (observed is null && expectedAddress is null) return false;
            if (observed is null || !Owned(observed) || Text(observed, addressKey) is not { Length: > 0 } address
                || expectedAddress is not null && address != expectedAddress)
                throw new Failure("UnknownWriteOutcome", true);

            var matches = ManagedFieldsMatch(observed, fields) && (confirmCredential?.Invoke(observed) ?? true);
            if (!matches && expectedAddress is null) throw new Failure("UnknownWriteOutcome", true);
            return matches;
        }

        private async Task ReconcileMappersAsync()
        {
            stage = "mapper-reconcile";
            var nodes = (await ReadAsync(MapperRoot).ConfigureAwait(false))!.AsArray();
            foreach (var mapper in desired.Mappers)
            {
                var current = Find(nodes, "name", mapper.Name);
                if (current is not null && !Owned(current)) throw new Failure("UnmanagedCollision");
                var fields = MapperFields(mapper);
                if (ManagedItemMatches(current, fields)) continue;
                var patch = CreateManagedPatch(fields, current, "config");
                string? mapperId = null;
                if (current is not null)
                {
                    if (Text(current, "id") is not { Length: > 0 } id)
                        throw new InvalidDataException("Managed mapper is missing its update address.");
                    mapperId = id;
                    patch["id"] = mapperId;
                }
                await WriteAsync(mapperId is null ? HttpMethod.Post : HttpMethod.Put,
                    mapperId is null ? MapperRoot : MapperRoot + "/" + Uri.EscapeDataString(mapperId), patch,
                    async () =>
                    {
                        var observed = Find((await ReadAsync(MapperRoot).ConfigureAwait(false))!.AsArray(), "name", mapper.Name);
                        return ConfirmManagedWrite(observed, fields, addressKey: "id", expectedAddress: mapperId);
                    }).ConfigureAwait(false);
            }
            await RemoveManagedItemsAsync(nodes, desired.RemoveMappers, MapperRoot, lookupKey: "name", deleteKey: "id").ConfigureAwait(false);
        }
        private async Task ReconcileBrokersAsync()
        {
            stage = "broker-reconcile";
            var nodes = (await ReadAsync(BrokerRoot).ConfigureAwait(false))!.AsArray();
            foreach (var broker in desired.Brokers)
            {
                var current = Find(nodes, "alias", broker.Alias);
                if (current is not null && !Owned(current)) throw new Failure("UnmanagedCollision");
                var fields = BrokerFields(broker);
                var google = broker.ProviderId == "google";
                if (ManagedItemMatches(current, fields))
                {
                    if (!google) continue;
                    ValidateExistingGoogleSecretShape(current);
                }
                var patch = CreateManagedPatch(fields, current, "config");
                if (google)
                {
                    if (broker.DisplayName is null && current?["displayName"] is { } existingDisplayName)
                        patch["displayName"] = existingDisplayName.DeepClone();
                    var config = patch["config"]!.AsObject();
                    foreach (var (key, _) in DisabledBrokerEndpoints)
                        config.Remove(key);
                    config.Remove("logoutUrl");
                    config.Remove("issuer");
                    config[BrokerSecretField] = credentials.BrokerSecrets![broker.Alias];
                }
                var expectedAlias = current is null ? null : broker.Alias;
                await WriteAsync(expectedAlias is null ? HttpMethod.Post : HttpMethod.Put,
                    expectedAlias is null ? BrokerRoot : BrokerRoot + "/" + Uri.EscapeDataString(expectedAlias),
                    patch, async () =>
                    {
                        var observed = Find((await ReadAsync(BrokerRoot).ConfigureAwait(false))!.AsArray(), "alias", broker.Alias);
                        return ConfirmManagedWrite(observed, fields, addressKey: "alias", expectedAddress: expectedAlias,
                            confirmCredential: google ? item => GoogleSecretMatches(item, broker) : null);
                    }).ConfigureAwait(false);
            }
            await RemoveManagedItemsAsync(nodes, desired.RemoveBrokers, BrokerRoot, lookupKey: "alias", deleteKey: "alias").ConfigureAwait(false);
        }

        /// <summary>Removes explicitly named, package-owned items from one managed collection.</summary>
        /// <remarks>An uncertain delete is confirmed by absence. If the item remains present, its ownership
        /// and delete address must still match before the worker can retry.</remarks>
        private async Task RemoveManagedItemsAsync(
            JsonArray items, ImmutableArray<string> removals, string collectionPath, string lookupKey, string deleteKey)
        {
            foreach (var name in removals)
            {
                var current = Find(items, lookupKey, name);
                if (current is null) continue;
                if (!Owned(current)) throw new Failure("UnmanagedCollision");
                var deleteId = Text(current, deleteKey) ?? throw new InvalidDataException("Managed removal is missing its delete address.");

                await WriteAsync(HttpMethod.Delete, collectionPath + "/" + Uri.EscapeDataString(deleteId), null, async () =>
                {
                    var refreshed = (await ReadAsync(collectionPath).ConfigureAwait(false))!.AsArray();
                    var observed = Find(refreshed, lookupKey, name);
                    if (observed is null) return true;
                    if (!Owned(observed) || Text(observed, deleteKey) != deleteId) throw new Failure("UnknownWriteOutcome", true);
                    return false;
                }).ConfigureAwait(false);
            }
        }
        private async Task VerifyManagedAsync()
        {
            var mappers = (await ReadAsync(MapperRoot).ConfigureAwait(false))!.AsArray();
            var brokers = (await ReadAsync(BrokerRoot).ConfigureAwait(false))!.AsArray();
            if (desired.Mappers.Any(mapper => !ManagedItemMatches(Find(mappers, "name", mapper.Name), MapperFields(mapper)))
                || desired.Brokers.Any(broker => !BrokerMatches(Find(brokers, "alias", broker.Alias), broker, BrokerFields(broker)))
                || desired.RemoveMappers.Any(name => Find(mappers, "name", name) is not null)
                || desired.RemoveBrokers.Any(alias => Find(brokers, "alias", alias) is not null)) throw new Failure("ReadbackMismatch");
        }
        private async Task VerifyChallengeAsync()
        {
            using var metadataRequest = new HttpRequestMessage(HttpMethod.Get, "realms/" + desired.Realm + "/.well-known/openid-configuration");
            using var metadata = await http.SendAsync(metadataRequest, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!metadata.IsSuccessStatusCode || Text(await JsonAsync(metadata).ConfigureAwait(false), "issuer") != desired.Authority) throw new Failure("IssuerMismatch");
            var verifierBytes = RandomNumberGenerator.GetBytes(32);
            var verifier = Base64Url.EncodeToString(verifierBytes);
            var challengeBytes = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
            var challengeValue = Base64Url.EncodeToString(challengeBytes);
            CryptographicOperations.ZeroMemory(verifierBytes);
            CryptographicOperations.ZeroMemory(challengeBytes);
            var path = "realms/" + desired.Realm + "/protocol/openid-connect/auth?client_id=" + Uri.EscapeDataString(desired.ClientId)
                + "&response_type=code&scope=openid&redirect_uri=" + Uri.EscapeDataString(desired.RedirectUris[0])
                + "&state=issue888&nonce=issue888&code_challenge=" + Uri.EscapeDataString(challengeValue)
                + "&code_challenge_method=S256";
            using var challenge = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (challenge.StatusCode != HttpStatusCode.OK || !(await BodyAsync(challenge, 16 * 1024).ConfigureAwait(false)).Contains("kc-form-login", StringComparison.Ordinal)) throw new Failure("ChallengeRejected");
        }

        private async Task<JsonNode?> ReadAsync(string path, bool absent = false)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var request = Request(HttpMethod.Get, path, null);
                HttpResponseMessage? reply = null;
                try { reply = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false); }
                catch (HttpRequestException) { await RetryAsync(null).ConfigureAwait(false); continue; }
                using (reply)
                {
                    readbacks++;
                    if (absent && reply.StatusCode == HttpStatusCode.NotFound) return null;
                    if (reply.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new Failure("AuthorizationDenied", UnknownPending);
                    if (Transient(reply.StatusCode)) { await RetryAsync(reply).ConfigureAwait(false); continue; }
                    if (!reply.IsSuccessStatusCode) throw new Failure("ReadbackRejected", UnknownPending);
                    return await JsonAsync(reply).ConfigureAwait(false);
                }
            }
        }
        private HttpRequestMessage Request(HttpMethod method, string path, JsonNode? body)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            return request;
        }
        private async Task WriteAsync(HttpMethod method, string path, JsonNode? body, Func<Task<bool>> confirm)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var request = Request(method, path, body);
                HttpResponseMessage? reply = null;
                Writes++;
                UnknownPending = true;
                try { reply = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false); }
                catch (HttpRequestException) { }
                using (reply)
                {
                    if (reply?.IsSuccessStatusCode == true) { UnknownPending = false; return; }
                    if (reply?.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) { UnknownPending = false; throw new Failure("AuthorizationDenied"); }
                    if (reply is not null && !Transient(reply.StatusCode)) { UnknownPending = false; throw new Failure("WriteRejected"); }
                    unknownWrites++;
                    // Every uncertain write is observed before any repeat. A failed/masked observation keeps uncertainty.
                    bool observed;
                    try { observed = await confirm().ConfigureAwait(false); }
                    catch (Exception) { throw new Failure("UnknownWriteOutcome", true); }
                    UnknownPending = false;
                    if (observed) return;
                    await RetryAsync(reply).ConfigureAwait(false);
                }
            }
        }
        private async Task RetryAsync(HttpResponseMessage? response)
        {
            if (retries >= 2) throw new Failure("RetryExhausted", UnknownPending);
            var delay = TimeSpan.FromMilliseconds(retries == 0 ? 500 : 1000);
            var requested = response?.Headers.RetryAfter?.Delta;
            if (response?.Headers.RetryAfter?.Date is { } date) requested = date - DateTimeOffset.UtcNow;
            if (requested > delay || clock.Elapsed + delay >= KeycloakWorkerProtocol.ReconciliationTimeout) throw new Failure("RetryBudgetRejected", UnknownPending);
            retries++;
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
        private static bool Transient(HttpStatusCode status) => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;
        private async Task<JsonNode> JsonAsync(HttpResponseMessage response) =>
            JsonNode.Parse(await BodyAsync(response, MaximumResponseBytes).ConfigureAwait(false))
                ?? throw new Failure("InvalidResponse", UnknownPending);
        private async Task<string> BodyAsync(HttpResponseMessage response, int limit)
        {
            if (response.Content.Headers.ContentLength > limit) throw new Failure("ResponseLimit", UnknownPending);
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read == 0) break;
                if (output.Length + read > limit) throw new Failure("ResponseLimit", UnknownPending);
                output.Write(buffer, 0, read);
            }
            return Encoding.UTF8.GetString(output.ToArray());
        }
        private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
