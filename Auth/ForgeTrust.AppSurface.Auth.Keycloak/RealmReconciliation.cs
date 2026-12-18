using System.Buffers.Text;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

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

    public override string ToString() => nameof(RealmReconcileCredentials);
}
/// <summary>The reconciliation outcome and its readback evidence.</summary>
/// <remarks>
/// On success, <see cref="DesiredDeclarationSha256"/> contains the lowercase SHA-256 of the UTF-8 JSON
/// desired declaration with its downgrade authorization cleared. Worker receipts serialize it as
/// <c>ManagedDigest</c>.
/// </remarks>
internal sealed record RealmReconcileResult(bool Ready, string Code, string Stage, int Writes, int Retries,
    int UnknownWrites, int Readbacks,
    [property: JsonPropertyName("ManagedDigest")] string? DesiredDeclarationSha256,
    string? RealmId, string? ClientInternalId, string Effect, string Recovery)
{
    public string ProviderAssurance { get; init; } = "NotRequested";
}

/// <summary>Internal finite generic reconciliation/readback core shared only with its coordinated worker.</summary>
/// <remarks>Owns declared generic fields, never application users, volume ownership or downstream readiness.</remarks>
internal static class RealmReconciler
{
    /// <summary>Validates and encodes the immutable nonsecret declaration without transport or credentials.</summary>
    /// <param name="desired">The declaration in the reconciliation worker's wire shape.</param>
    /// <param name="utf8Json">The exact bounded UTF-8 JSON on success; empty on rejection.</param>
    /// <returns><see langword="true"/> when the declaration satisfies the semantic and serialized size limits.</returns>
    internal static bool TrySerializeDeclaration(RealmReconcileDesired desired, out ReadOnlyMemory<byte> utf8Json)
    {
        try
        {
            _ = ValidateDeclaration(desired, out utf8Json);
            return true;
        }
        catch (Failure)
        {
            utf8Json = default;
            return false;
        }
    }

    /// <summary>Validates declaration-only semantics and size, yielding the wire bytes and the permitted transport origin.</summary>
    private static Uri ValidateDeclaration(RealmReconcileDesired desired, out ReadOnlyMemory<byte> utf8Json)
    {
        var approvedOrigins = ParseApprovedHttpsOrigins(desired.ApprovedHttpsOrigins);
        if (!Id(desired.Realm) || !Id(desired.ClientId) || !Uri.TryCreate(desired.Authority, UriKind.Absolute, out var authority)
            || !ValidAuthority(authority, desired.Realm, approvedOrigins)
            || !TryOrigin(desired.TransportOrigin ?? authority.GetLeftPart(UriPartial.Authority), out var expectedTransport)
            || !KeycloakEndpointPolicy.IsLoopbackHttpsOrigin(expectedTransport)
            || authority.IsLoopback && !SameOrigin(authority, expectedTransport)
            || desired.LoginThemeName is { } theme && !Id(theme)
            || !IsValidBrowserEndpoints(desired, approvedOrigins)
            || !IsValidManagedCollections(desired))
            throw new Failure("InvalidConfiguration");

        utf8Json = JsonSerializer.SerializeToUtf8Bytes(desired);
        if (utf8Json.Length > KeycloakWorkerProtocol.MaximumSerializedRealmDeclarationBytes)
            throw new Failure("InvalidConfiguration");

        return expectedTransport;
    }

    private static bool IsValidBrowserEndpoints(RealmReconcileDesired desired, Uri[] approvedOrigins) =>
        Values(desired.RedirectUris, 32, Endpoint) && Values(desired.PostLogoutRedirectUris, 32, Endpoint)
        && !desired.RedirectUris.Concat(desired.PostLogoutRedirectUris).Any(value => Uri.TryCreate(value, UriKind.Absolute, out var callback)
            && callback.Scheme == "https" && !callback.IsLoopback && !IsApprovedOrigin(callback, approvedOrigins))
        && Values(desired.WebOrigins, 32, static value => TryOrigin(value, out _))
        && !desired.WebOrigins.Any(value => Uri.TryCreate(value, UriKind.Absolute, out var webOrigin)
            && !webOrigin.IsLoopback && !IsApprovedOrigin(webOrigin, approvedOrigins))
        && !desired.RedirectUris.IsEmpty && !desired.PostLogoutRedirectUris.IsEmpty;

    private static bool IsValidManagedCollections(RealmReconcileDesired desired) =>
        !desired.Mappers.IsDefault && !desired.Brokers.IsDefault && !desired.RemoveMappers.IsDefault && !desired.RemoveBrokers.IsDefault
        && desired.Mappers.Length <= 128 && desired.Brokers.Length <= KeycloakWorkerProtocol.MaximumProviderProfiles
        && !desired.Mappers.Any(static mapper => mapper is null || !IsValidMapper(mapper))
        && !desired.Brokers.Any(static broker => broker is null || !IsValidBroker(broker))
        && Values(desired.RemoveMappers, 128, MapperName) && Values(desired.RemoveBrokers, 16, Id)
        && desired.Mappers.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() == desired.Mappers.Length
        && desired.Brokers.Select(x => x.Alias).Distinct(StringComparer.Ordinal).Count() == desired.Brokers.Length
        && !desired.Mappers.Any(x => desired.RemoveMappers.Contains(x.Name)) && !desired.Brokers.Any(x => desired.RemoveBrokers.Contains(x.Alias));

    private static bool IsValidMapper(RealmReconcileMapper mapper) =>
        MapperName(mapper.Name)
        && Id(mapper.Claim)
        && mapper.Value is { Length: <= 256 }
        && (mapper.UserAttribute is null || Id(mapper.UserAttribute))
        && (mapper.SessionNote is null || Id(mapper.SessionNote))
        && (mapper.UserAttribute is null || mapper.SessionNote is null);

    private static bool IsValidBroker(RealmReconcileBroker broker)
    {
        if (!Id(broker.Alias) || broker.ProviderId is not ("oidc" or "google"))
            return false;
        if (broker.DisplayName is { } display
            && (string.IsNullOrWhiteSpace(display) || display.Length > 128 || display.Any(char.IsControl)))
            return false;

        return broker.ProviderId == "oidc"
            ? !broker.Enabled && broker.ClientId is null
            : broker.Enabled && ClientIdentifier(broker.ClientId);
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
                || !KeycloakEndpointPolicy.IsDefaultPortHttpsOrigin(origin) || origin.IsLoopback)
                throw new Failure("InvalidConfiguration");
            _ = ReadIdnHost(origin);
            origins[index] = origin;
        }
        return origins;
    }

    private static bool Values(ImmutableArray<string> values, int maximum, Func<string, bool> valid) =>
        !values.IsDefault && values.Length <= maximum && values.All(valid) && values.Distinct(StringComparer.Ordinal).Count() == values.Length;
    private static bool Id(string? value) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static bool MapperName(string? value) => value is { Length: > 0 and <= 128 } && value == value.Trim() && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' ');
    private static bool ClientIdentifier(string? value) => value is { Length: > 0 and <= 512 } && !string.IsNullOrWhiteSpace(value) && value.All(c => !char.IsControl(c));
    private static bool TryOrigin(string value, out Uri origin) =>
        Uri.TryCreate(value, UriKind.Absolute, out origin!) && KeycloakEndpointPolicy.IsWebOrigin(origin);

    private static bool SameOrigin(Uri left, Uri right) => left.Scheme == right.Scheme
        && ReadIdnHost(left).Equals(ReadIdnHost(right), StringComparison.OrdinalIgnoreCase)
        && left.Port == right.Port;

    private static string ReadIdnHost(Uri uri)
    {
        try
        {
            return uri.IdnHost;
        }
        catch (UriFormatException)
        {
            // URI parsing can succeed before IDN host normalization rejects the hostname.
            throw new Failure("InvalidConfiguration");
        }
    }

    private static bool IsApprovedOrigin(Uri uri, Uri[] approvedOrigins) =>
        approvedOrigins.Any(origin => SameOrigin(uri, origin));

    private static bool ValidAuthority(Uri uri, string realm, Uri[] approvedOrigins) =>
        KeycloakEndpointPolicy.HasHttpsRealmIssuerShape(uri, realm)
        && (uri.IsLoopback || IsApprovedOrigin(uri, approvedOrigins));
    private static bool Endpoint(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0
        && uri.Fragment.Length == 0 && uri.Query.Length == 0 && !value.Contains('*') && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback);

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
            return session.Result(Completion.Rejected, error.Code, error.OutcomeUnknown);
        }
        catch (OperationCanceledException)
        {
            return session.Result(Completion.Cancelled, "Cancelled");
        }
        catch (Exception)
        {
            return session.Result(Completion.Unexpected, "Unexpected");
        }
    }

    private enum Completion { Ready, Rejected, Cancelled, Unexpected }

    private sealed class Failure(string code, bool outcomeUnknown = false) : Exception
    {
        internal string Code { get; } = code;
        internal bool OutcomeUnknown { get; } = outcomeUnknown;
    }

    private sealed class Session(HttpClient http, RealmReconcileDesired desired, RealmReconcileCredentials credentials, CancellationToken token)
    {
        private enum WriteReadback { Unresolved, Confirmed, RetryVerified }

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
        private readonly AdminApi adminApi = new(http, credentials, token);
        private string stage = "validation";
        private string? realmId, clientInternalId;
        private string? desiredDeclarationSha256;
        private string Admin => "admin/realms/" + Uri.EscapeDataString(desired.Realm);

        /// <summary>Derives the receipt's effect and recovery guidance from the session and the terminal outcome.</summary>
        /// <param name="completion">How the reconciliation attempt ended.</param>
        /// <param name="code">The stable diagnostic or success code.</param>
        /// <param name="outcomeUnknown">Whether a failure explicitly established uncertainty.</param>
        internal RealmReconcileResult Result(Completion completion, string code, bool outcomeUnknown = false)
        {
            var ready = completion == Completion.Ready;
            var unknown = adminApi.UnknownPending || outcomeUnknown;
            var effect = unknown ? "Unknown" : adminApi.Writes == 0 ? "None" : "Observed";
            var recovery = completion switch
            {
                Completion.Unexpected => "OwnerAction",
                _ when unknown => "InspectBeforeRetry",
                Completion.Rejected => "CorrectInput",
                _ => "NoRetry"
            };
            return new RealmReconcileResult(ready, code, stage, adminApi.Writes, adminApi.Retries, adminApi.UnknownWrites, adminApi.Readbacks,
                desiredDeclarationSha256, realmId, clientInternalId, effect, recovery)
            {
                ProviderAssurance = ready && desired.Brokers.Any(x => x.ProviderId == "google" && x.Enabled)
                    ? "ConfigurationObservedProviderUnverified" : "NotRequested"
            };
        }

        internal void Validate()
        {
            if (http.BaseAddress is not { } address || !KeycloakEndpointPolicy.IsLoopbackHttpsOrigin(address))
                throw new Failure("InvalidConfiguration");
            var expectedTransport = ValidateDeclaration(desired, out _);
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
            await adminApi.AuthenticateAsync().ConfigureAwait(false);
            stage = "realm-reconcile";
            var realmFields = RealmFields();
            var realm = await adminApi.ReadAsync(Admin, true).ConfigureAwait(false);

            // For a create, only absence permits a retry. Retain a confirmed create's observation for client reconciliation.
            // For an update, only readback of the selected realm can confirm the write or permit a retry.
            async Task<WriteReadback> ConfirmRealmWriteAsync(string? expectedId)
            {
                var observed = await adminApi.ReadAsync(Admin, true).ConfigureAwait(false);
                if (!TryQualifyUpsertReadback(observed, NonBlankText(observed, "id"), expectedId, out var disposition))
                    return disposition;

                var readback = ClassifyQualifiedWrite(ManagedFieldsMatch(observed, realmFields), expectedId);
                if (expectedId is null && readback == WriteReadback.Confirmed)
                    realm = observed;
                return readback;
            }

            if (realm is null)
            {
                await adminApi.WriteAsync(HttpMethod.Post, "admin/realms", realmFields, () => ConfirmRealmWriteAsync(null)).ConfigureAwait(false);
                realm ??= await adminApi.ReadAsync(Admin).ConfigureAwait(false);
            }
            var selectedRealmId = Text(realm, "id");
            if (string.IsNullOrWhiteSpace(selectedRealmId)) throw new Failure("ReadbackMismatch");
            realmId = selectedRealmId;
            if (!ManagedFieldsMatch(realm, realmFields))
                await adminApi.WriteAsync(HttpMethod.Put, Admin, realmFields, () => ConfirmRealmWriteAsync(selectedRealmId)).ConfigureAwait(false);
            stage = "client-reconcile";
            var clientFields = ClientFields();
            var client = await FindClientAsync().ConfigureAwait(false);
            if (client is not null && client["publicClient"]?.GetValue<bool>() == false && !desired.Confidential && !desired.AllowPublicDowngrade)
                throw new Failure("DowngradeDenied");
            if (client is null)
            {
                await adminApi.WriteAsync(HttpMethod.Post, Admin + "/clients", ClientPatch(clientFields, null),
                    () => ConfirmClientWriteAsync(clientFields)).ConfigureAwait(false);
                client = await FindClientAsync().ConfigureAwait(false) ?? throw new Failure("ReadbackMismatch");
            }
            var selectedId = NonBlankText(client, "id") ?? throw new Failure("ReadbackMismatch");
            clientInternalId = selectedId;
            if (!await ClientMatchesAsync(client, clientFields, selectedId).ConfigureAwait(false))
                await adminApi.WriteAsync(HttpMethod.Put, Admin + "/clients/" + Uri.EscapeDataString(selectedId), ClientPatch(clientFields, client),
                    () => ConfirmClientWriteAsync(clientFields, selectedId)).ConfigureAwait(false);
            await ReconcileMappersAsync().ConfigureAwait(false);
            await ReconcileBrokersAsync().ConfigureAwait(false);
            stage = "effective-readback";
            var verifiedRealm = await adminApi.ReadAsync(Admin).ConfigureAwait(false);
            if (Text(verifiedRealm, "id") != selectedRealmId || !ManagedFieldsMatch(verifiedRealm, realmFields))
                throw new Failure("ReadbackMismatch");
            var verifiedClient = await FindClientAsync().ConfigureAwait(false);
            if (NonBlankText(verifiedClient, "id") != selectedId
                || !await ClientMatchesAsync(verifiedClient, clientFields, selectedId).ConfigureAwait(false))
                throw new Failure("ReadbackMismatch");
            await VerifyManagedAsync().ConfigureAwait(false);
            stage = "metadata-challenge";
            await VerifyChallengeAsync().ConfigureAwait(false);
            desiredDeclarationSha256 = Hash(JsonSerializer.SerializeToUtf8Bytes(desired with { AllowPublicDowngrade = false }));
            stage = "ready";
            return Result(Completion.Ready, "Ready");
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
        private static string? NonBlankText(JsonNode? node, string key)
        {
            var value = Text(node, key);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static bool Bool(JsonNode? node, string key, bool expected) => node?[key]?.GetValue<bool>() == expected;

        /// <summary>Compares the identified client's managed fields before reading a required confidential credential.</summary>
        private async Task<bool> ClientMatchesAsync(JsonNode? node, JsonObject fields, string internalId)
        {
            // Public clients can omit the authenticator in readback even though the write includes it.
            var expectedFields = desired.Confidential ? fields : fields.Where(field => field.Key != ClientAuthenticatorField);
            return ManagedFieldsMatch(node, expectedFields)
                && (!desired.Confidential || await SecretMatchesAsync(internalId).ConfigureAwait(false));
        }

        private static bool StringsMatch(JsonNode? node, JsonArray expected) => node is JsonArray array
            && array.Select(value => value!.GetValue<string>()).Order(StringComparer.Ordinal)
                .SequenceEqual(expected.Select(value => value!.GetValue<string>()).Order(StringComparer.Ordinal));
        private async Task<JsonNode?> FindClientAsync()
        {
            var clients = (await adminApi.ReadAsync(Admin + "/clients?clientId=" + Uri.EscapeDataString(desired.ClientId)).ConfigureAwait(false))!.AsArray();
            if (clients.Count > 1) throw new Failure("AmbiguousIdentity");
            return clients.SingleOrDefault();
        }
        /// <summary>Checks an uncertain client write without changing the session's selected client.</summary>
        /// <remarks>Only absence authorizes a repeated create. An update requires the selected internal ID.</remarks>
        private async Task<WriteReadback> ConfirmClientWriteAsync(JsonObject fields, string? expectedId = null)
        {
            var found = await FindClientAsync().ConfigureAwait(false);
            var observedId = NonBlankText(found, "id");
            if (!TryQualifyUpsertReadback(found, observedId, expectedId, out var disposition))
                return disposition;

            var matches = await ClientMatchesAsync(found, fields, observedId).ConfigureAwait(false);
            return ClassifyQualifiedWrite(matches, expectedId);
        }
        private async Task<bool> SecretMatchesAsync(string internalId)
        {
            var value = await adminApi.ReadAsync(Admin + "/clients/" + Uri.EscapeDataString(internalId) + "/client-secret").ConfigureAwait(false);
            var comparison = CompareSecretReadback(Text(value, "value"), credentials.ClientSecret!, allowMaskedValue: false);
            if (comparison == SecretReadback.Unavailable) throw new Failure("CredentialReadbackUnavailable");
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

        private ManagedCollection MapperCollection =>
            new(Admin + "/clients/" + Uri.EscapeDataString(clientInternalId!) + "/protocol-mappers/models", "name", "id");

        private ManagedCollection BrokerCollection => new(Admin + "/identity-provider/instances", "alias", "alias");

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
                foreach (var (key, _) in DisabledBrokerEndpoints)
                    config[key] = null;
                config["logoutUrl"] = null;
                config["issuer"] = null;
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
            if (comparison == SecretReadback.Unavailable) throw new Failure("UnknownWriteOutcome", outcomeUnknown: true);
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

        /// <summary>Defines how a managed collection locates an item and addresses it for a mutation.</summary>
        private readonly record struct ManagedCollection(string Path, string LookupKey, string AddressKey)
        {
            /// <summary>Finds the exact declared item or fails if its lookup key is ambiguous.</summary>
            internal JsonNode? Find(JsonArray nodes, string value)
            {
                var lookupKey = LookupKey;
                var matching = nodes.Where(node => Text(node, lookupKey) == value).ToArray();
                if (matching.Length > 1) throw new Failure("AmbiguousIdentity");
                return matching.SingleOrDefault();
            }

            /// <summary>Reads the nonblank address required for a mutation or its confirmation.</summary>
            internal string? AddressOf(JsonNode? node) => NonBlankText(node, AddressKey);

            /// <summary>Qualifies the address of an existing item before issuing a mutation.</summary>
            /// <exception cref="InvalidDataException">The item lacks a nonblank address.</exception>
            internal string RequireAddress(JsonNode node) => AddressOf(node)
                ?? throw new InvalidDataException("Managed item is missing its mutation address.");

            /// <summary>Builds the path for an item whose address has been qualified.</summary>
            internal string ItemPath(string address) => Path + "/" + Uri.EscapeDataString(address);
        }

        /// <summary>Confirms an uncertain managed write or establishes that it may be retried.</summary>
        /// <remarks>For a create, only observed absence permits a repeat. For an update, readback must still name
        /// the same package-owned address before an unapplied update may be retried.</remarks>
        private static WriteReadback ConfirmManagedWrite(JsonNode? observed, JsonObject fields, ManagedCollection collection,
            string? expectedAddress, Func<JsonNode, bool>? confirmCredential = null)
        {
            var address = Owned(observed) ? collection.AddressOf(observed) : null;
            if (!TryQualifyUpsertReadback(observed, address, expectedAddress, out var disposition))
                return disposition;

            var matches = ManagedFieldsMatch(observed, fields) && (confirmCredential?.Invoke(observed) ?? true);
            return ClassifyQualifiedWrite(matches, expectedAddress);
        }

        /// <summary>Qualifies a create or update readback for managed-field comparison.</summary>
        /// <remarks>Callers supply a nonblank address only after any resource-specific ownership check.
        /// An absent create target permits retry. Missing or mismatched identity on an observed resource is unresolved.</remarks>
        private static bool TryQualifyUpsertReadback([NotNullWhen(true)] JsonNode? observed,
            [NotNullWhen(true)] string? observedAddress, string? expectedAddress, out WriteReadback disposition)
        {
            disposition = observed is null && expectedAddress is null
                ? WriteReadback.RetryVerified
                : WriteReadback.Unresolved;
            return observed is not null && observedAddress is not null
                && (expectedAddress is null || observedAddress == expectedAddress);
        }

        /// <summary>Classifies readback of an identified resource after its address and ownership checks have passed.</summary>
        private static WriteReadback ClassifyQualifiedWrite(bool matches, string? expectedAddress)
        {
            if (matches) return WriteReadback.Confirmed;
            return expectedAddress is null ? WriteReadback.Unresolved : WriteReadback.RetryVerified;
        }

        private async Task ReconcileMappersAsync()
        {
            stage = "mapper-reconcile";
            var collection = MapperCollection;
            var nodes = (await adminApi.ReadAsync(collection.Path).ConfigureAwait(false))!.AsArray();
            foreach (var mapper in desired.Mappers)
            {
                var current = collection.Find(nodes, mapper.Name);
                if (current is not null && !Owned(current)) throw new Failure("UnmanagedCollision");
                var fields = MapperFields(mapper);
                if (ManagedItemMatches(current, fields)) continue;
                var patch = CreateManagedPatch(fields, current, "config");
                var mapperId = current is null ? null : collection.RequireAddress(current);
                if (mapperId is not null) patch[collection.AddressKey] = mapperId;
                await WriteManagedItemAsync(collection, mapper.Name, mapperId, patch: patch, fields: fields)
                    .ConfigureAwait(false);
            }
            await RemoveManagedItemsAsync(nodes, desired.RemoveMappers, collection).ConfigureAwait(false);
        }
        private async Task ReconcileBrokersAsync()
        {
            stage = "broker-reconcile";
            var collection = BrokerCollection;
            var nodes = (await adminApi.ReadAsync(collection.Path).ConfigureAwait(false))!.AsArray();
            foreach (var broker in desired.Brokers)
            {
                var current = collection.Find(nodes, broker.Alias);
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
                    patch["config"]![BrokerSecretField] = credentials.BrokerSecrets![broker.Alias];
                }
                var expectedAlias = current is null ? null : collection.RequireAddress(current);
                await WriteManagedItemAsync(collection, broker.Alias, expectedAlias, patch: patch, fields: fields,
                    confirmCredential: google ? item => GoogleSecretMatches(item, broker) : null).ConfigureAwait(false);
            }
            await RemoveManagedItemsAsync(nodes, desired.RemoveBrokers, collection).ConfigureAwait(false);
        }

        /// <summary>Creates or updates a managed item and rereads its collection after an uncertain write.</summary>
        /// <param name="collection">The collection that supplies lookup and mutation addresses.</param>
        /// <param name="lookupValue">The declared name or alias used to find the item on readback.</param>
        /// <param name="expectedAddress">The qualified address of an existing item, or null for a create.</param>
        /// <param name="patch">The request body, including any per-item write-only fields.</param>
        /// <param name="fields">The managed fields that must match on readback.</param>
        /// <param name="confirmCredential">An optional credential check after identity and managed fields match.</param>
        private Task WriteManagedItemAsync(ManagedCollection collection, string lookupValue, string? expectedAddress,
            JsonObject patch, JsonObject fields, Func<JsonNode, bool>? confirmCredential = null)
        {
            var method = expectedAddress is null ? HttpMethod.Post : HttpMethod.Put;
            var path = expectedAddress is null ? collection.Path : collection.ItemPath(expectedAddress);
            return adminApi.WriteAsync(method, path, patch, async () =>
            {
                var refreshed = (await adminApi.ReadAsync(collection.Path).ConfigureAwait(false))!.AsArray();
                var observed = collection.Find(refreshed, lookupValue);
                return ConfirmManagedWrite(observed, fields, collection, expectedAddress, confirmCredential);
            });
        }

        /// <summary>Removes explicitly named, package-owned items from one managed collection.</summary>
        /// <remarks>An uncertain delete is confirmed by absence. If the item remains present, its ownership
        /// and delete address must still match before the worker can retry.</remarks>
        private async Task RemoveManagedItemsAsync(
            JsonArray items, ImmutableArray<string> removals, ManagedCollection collection)
        {
            foreach (var name in removals)
            {
                var current = collection.Find(items, name);
                if (current is null) continue;
                if (!Owned(current)) throw new Failure("UnmanagedCollision");
                var deleteId = collection.RequireAddress(current);

                await adminApi.WriteAsync(HttpMethod.Delete, collection.ItemPath(deleteId), null, async () =>
                {
                    var refreshed = (await adminApi.ReadAsync(collection.Path).ConfigureAwait(false))!.AsArray();
                    var observed = collection.Find(refreshed, name);
                    if (observed is null) return WriteReadback.Confirmed;
                    return Owned(observed) && collection.AddressOf(observed) == deleteId
                        ? WriteReadback.RetryVerified
                        : WriteReadback.Unresolved;
                }).ConfigureAwait(false);
            }
        }
        private async Task VerifyManagedAsync()
        {
            var mapperCollection = MapperCollection;
            var brokerCollection = BrokerCollection;
            var mappers = (await adminApi.ReadAsync(mapperCollection.Path).ConfigureAwait(false))!.AsArray();
            var brokers = (await adminApi.ReadAsync(brokerCollection.Path).ConfigureAwait(false))!.AsArray();
            if (desired.Mappers.Any(mapper => !ManagedItemMatches(mapperCollection.Find(mappers, mapper.Name), MapperFields(mapper)))
                || desired.Brokers.Any(broker => !BrokerMatches(brokerCollection.Find(brokers, broker.Alias), broker, BrokerFields(broker)))
                || desired.RemoveMappers.Any(name => mapperCollection.Find(mappers, name) is not null)
                || desired.RemoveBrokers.Any(alias => brokerCollection.Find(brokers, alias) is not null)) throw new Failure("ReadbackMismatch");
        }
        private async Task VerifyChallengeAsync()
        {
            using var metadataRequest = new HttpRequestMessage(HttpMethod.Get, "realms/" + desired.Realm + "/.well-known/openid-configuration");
            using var metadata = await http.SendAsync(metadataRequest, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!metadata.IsSuccessStatusCode || Text(await JsonAsync(metadata, token).ConfigureAwait(false), "issuer") != desired.Authority) throw new Failure("IssuerMismatch");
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
            if (challenge.StatusCode != HttpStatusCode.OK) throw new Failure("ChallengeRejected");
            var body = await ReadCompleteBodyAsync(challenge, KeycloakResponseBody.AuthorizationChallengeLimit, token).ConfigureAwait(false);
            if (!body.Contains("kc-form-login", StringComparison.Ordinal)) throw new Failure("ChallengeRejected");
        }

        private static async Task<JsonNode> JsonAsync(HttpResponseMessage response, CancellationToken token) =>
            JsonNode.Parse(await ReadCompleteBodyAsync(response, MaximumResponseBytes, token).ConfigureAwait(false))
                ?? throw new Failure("InvalidResponse");
        private static async Task<string> ReadCompleteBodyAsync(HttpResponseMessage response, int limit, CancellationToken token) =>
            await KeycloakResponseBody.ReadAsync(response.Content, limit, requireComplete: true, token).ConfigureAwait(false)
                ?? throw new Failure("ResponseLimit");

        /// <summary>Owns administrator authentication, the shared retry budget, and transport receipts.</summary>
        private sealed class AdminApi(HttpClient http, RealmReconcileCredentials credentials, CancellationToken token)
        {
            private readonly Stopwatch clock = Stopwatch.StartNew();
            private string? bearer;
            internal int Writes { get; private set; }
            internal int Retries { get; private set; }
            internal int UnknownWrites { get; private set; }
            internal int Readbacks { get; private set; }
            internal bool UnknownPending { get; private set; }

            internal async Task AuthenticateAsync()
            {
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
                    bearer = Text(await JsonAsync(reply, token).ConfigureAwait(false), "access_token");
                    if (string.IsNullOrEmpty(bearer)) throw new Failure("AuthenticationRejected");
                }
            }

            internal async Task<JsonNode?> ReadAsync(string path, bool absent = false)
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    using var request = Request(HttpMethod.Get, path, null);
                    HttpResponseMessage reply;
                    try { reply = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false); }
                    catch (HttpRequestException) { await RetryAsync(null).ConfigureAwait(false); continue; }
                    RetryConditionHeaderValue? retryAfter;
                    using (reply)
                    {
                        Readbacks++;
                        if (absent && reply.StatusCode == HttpStatusCode.NotFound) return null;
                        if (reply.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                            throw new Failure("AuthorizationDenied");
                        if (reply.IsSuccessStatusCode) return await JsonAsync(reply, token).ConfigureAwait(false);
                        if (!Transient(reply.StatusCode)) throw new Failure("ReadbackRejected");
                        retryAfter = reply.Headers.RetryAfter;
                    }
                    await RetryAsync(retryAfter).ConfigureAwait(false);
                }
            }
            private HttpRequestMessage Request(HttpMethod method, string path, JsonNode? body)
            {
                var request = new HttpRequestMessage(method, path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                return request;
            }
            internal async Task WriteAsync(HttpMethod method, string path, JsonNode? body, Func<Task<WriteReadback>> confirm)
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
                    RetryConditionHeaderValue? retryAfter;
                    using (reply)
                    {
                        if (reply is not null && !Transient(reply.StatusCode))
                        {
                            UnknownPending = false;
                            if (reply.IsSuccessStatusCode) return;
                            throw new Failure(reply.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                                ? "AuthorizationDenied" : "WriteRejected");
                        }
                        UnknownWrites++;
                        retryAfter = reply?.Headers.RetryAfter;
                    }

                    // Every uncertain write is observed before any repeat. A failed or masked observation keeps uncertainty.
                    WriteReadback readback;
                    try { readback = await confirm().ConfigureAwait(false); }
                    catch (Exception) { throw new Failure("UnknownWriteOutcome", outcomeUnknown: true); }
                    if (readback is not (WriteReadback.Confirmed or WriteReadback.RetryVerified))
                        throw new Failure("UnknownWriteOutcome", outcomeUnknown: true);

                    UnknownPending = false;
                    if (readback == WriteReadback.Confirmed) return;
                    await RetryAsync(retryAfter).ConfigureAwait(false);
                }
            }
            /// <summary>Admits a retry under the session budget using the previous response's captured retry hint.</summary>
            private async Task RetryAsync(RetryConditionHeaderValue? retryAfter)
            {
                if (Retries >= 2) throw new Failure("RetryExhausted");
                var delay = TimeSpan.FromMilliseconds(Retries == 0 ? 500 : 1000);
                var requested = retryAfter?.Delta;
                if (retryAfter?.Date is { } date) requested = date - DateTimeOffset.UtcNow;
                if (requested > delay || clock.Elapsed + delay >= KeycloakWorkerProtocol.ReconciliationTimeout) throw new Failure("RetryBudgetRejected");
                Retries++;
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            private static bool Transient(HttpStatusCode status) => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;
        }

        private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
