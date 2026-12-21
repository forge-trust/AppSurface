using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>One independently reviewed mapper name or broker alias and its immutable Keycloak ID.</summary>
/// <remarks>Use a broker's internalId, never its mutable alias, as the ID.</remarks>
internal sealed record RealmAdoptionTarget(string Name, string InternalId);

/// <summary>One-use authorization to mark an existing local confidential client's mappers and realm broker.</summary>
/// <remarks>
/// Supply the independently reviewed declaration and exact existing IDs under the local owner's exclusive lease.
/// Each list follows declaration order. This plan is separate from the startup declaration and worker protocol.
/// It cannot authorize creates, configuration repair, public downgrade, or removal.
/// </remarks>
internal sealed record RealmAdoptionPlan(RealmReconcileDesired Reviewed, string RealmId, string ClientInternalId,
    ImmutableArray<RealmAdoptionTarget> Mappers, ImmutableArray<RealmAdoptionTarget> Brokers);

internal static partial class RealmReconciler
{
    /// <summary>Checks the entire reviewed plan without writing or issuing a readiness receipt.</summary>
    /// <remarks>Only AdoptionPreflightPassed indicates success. The caller must separately authorize apply.</remarks>
    internal static Task<RealmReconcileResult> PreflightAdoptionAsync(HttpClient http, RealmAdoptionPlan plan,
        RealmReconcileCredentials credentials, CancellationToken cancellationToken) =>
        ExecuteAsync(http, plan.Reviewed, credentials, cancellationToken, session => session.AdoptAsync(plan, preview: true));

    /// <summary>Revalidates a reviewed local plan and transfers ownership in place before normal startup.</summary>
    /// <remarks>
    /// Requires the same exclusive owner, pinned transport and typed bindings as local reconciliation.
    /// Re-entry accepts an already marked item only at its original ID and exact reviewed shape.
    /// A Google binding is always reasserted. Masked readback cannot confirm an uncertain PUT.
    /// </remarks>
    internal static Task<RealmReconcileResult> AdoptAsync(HttpClient http, RealmAdoptionPlan plan,
        RealmReconcileCredentials credentials, CancellationToken cancellationToken) =>
        ExecuteAsync(http, plan.Reviewed, credentials, cancellationToken, session => session.AdoptAsync(plan, preview: false));

    private sealed partial class Session
    {
        private static readonly string[] OptionalFalseGoogleFlags =
            ["addReadTokenRoleOnCreate", "authenticateByDefault", "hideOnLogin"];

        private bool adopting;

        private sealed record Transfer(string Path, JsonObject Resource, RealmReconcileBroker? Broker)
        {
            internal bool Marked => Owned(Resource);
        }

        /// <summary>Runs a bounded migration with full preflight, per-write observation and final effective verification.</summary>
        internal async Task<RealmReconcileResult> AdoptAsync(RealmAdoptionPlan plan, bool preview)
        {
            adopting = true;
            ValidatePlan(plan);
            token.ThrowIfCancellationRequested();
            stage = "administrator-authentication";
            await adminApi.AuthenticateAsync().ConfigureAwait(false);
            stage = "adoption-preflight";
            await VerifyChallengeAsync().ConfigureAwait(false);
            var items = await InspectPlanAsync(plan).ConfigureAwait(false);
            if (preview)
                return Result(Completion.Preview, "AdoptionPreflightPassed");

            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                if (item.Marked && item.Broker is null) continue;
                stage = item.Broker is null ? "mapper-adoption" : "broker-adoption";
                // Preserve the entire qualified representation, including explicit server defaults.
                var patch = item.Resource.DeepClone();
                patch["config"]![OwnerKey] = Owner;
                if (item.Broker is { } broker)
                    patch["config"]![BrokerSecretField] = credentials.BrokerSecrets![broker.Alias];

                // Never retry an uncertain transfer. Even a matching marker cannot attest a hidden credential.
                await adminApi.WriteAsync(HttpMethod.Put, item.Path, patch, async () =>
                {
                    var observed = (await InspectPlanAsync(plan).ConfigureAwait(false))[index];
                    return observed.Marked && (item.Broker is null || GoogleSecretMatches(observed.Resource, item.Broker))
                        ? WriteReadback.Confirmed : WriteReadback.Unresolved;
                }).ConfigureAwait(false);

                stage = "adoption-readback";
                var refreshed = await InspectPlanAsync(plan).ConfigureAwait(false);
                for (var i = 0; i < items.Count; i++)
                    if (refreshed[i].Marked != (i == index || items[i].Marked))
                        throw new Failure("ReadbackMismatch");
                items = refreshed;
            }

            // InspectPlanAsync checks exact shapes and original IDs, including when all mappers were already marked.
            return await ReadyAsync().ConfigureAwait(false);
        }

        /// <summary>Limits transfer to one attribute, one session note and one enabled Google provider at most.</summary>
        private void ValidatePlan(RealmAdoptionPlan plan)
        {
            // Declaration validation already requires the exact normalized /realms/{realm} issuer path.
            // Broker aliases are separate path segments, so they still need the dot-segment check below.
            if (!desired.Confidential || desired.AllowPublicDowngrade || desired.Realm == "master"
                || !desired.RemoveMappers.IsEmpty || !desired.RemoveBrokers.IsEmpty
                || desired.Mappers.IsEmpty && desired.Brokers.IsEmpty
                || desired.Mappers.Any(m => m.UserAttribute is null && m.SessionNote is null)
                || desired.Mappers.Count(m => m.UserAttribute is not null) > 1
                || desired.Mappers.Count(m => m.SessionNote is not null) > 1
                || desired.Brokers.Length > 1 || desired.Brokers.Any(b => b.ProviderId != "google" || b.Alias is "." or "..")
                || !ValidId(plan.RealmId) || !ValidId(plan.ClientInternalId)
                || !Bound(plan.Mappers, desired.Mappers.Select(m => m.Name))
                || !Bound(plan.Brokers, desired.Brokers.Select(b => b.Alias)))
                throw new Failure("InvalidAdoptionPlan");
            if (credentials.ClientSecret!.All(c => c == '*')
                || desired.Brokers.Any(b => credentials.BrokerSecrets![b.Alias].All(c => c == '*')))
                throw new Failure("InvalidBinding");

            static bool ValidId(string id) => id is { Length: > 0 and <= 128 }
                && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

            static bool Bound(ImmutableArray<RealmAdoptionTarget> targets, IEnumerable<string> names) =>
                !targets.IsDefault && targets.All(t => t is not null && ValidId(t.InternalId))
                && targets.Select(t => t.InternalId).Distinct(StringComparer.Ordinal).Count() == targets.Length
                && targets.Select(t => t.Name).SequenceEqual(names, StringComparer.Ordinal);
        }

        /// <summary>Checks the original realm and client, secret, and every target before returning any transfer.</summary>
        private async Task<List<Transfer>> InspectPlanAsync(RealmAdoptionPlan plan)
        {
            var realm = await adminApi.ReadAsync(Admin, true).ConfigureAwait(false);
            if (Text(realm, "id") != plan.RealmId || !ManagedFieldsMatch(realm, RealmFields()))
                throw new Failure("AdoptionMismatch");
            var client = await FindClientAsync().ConfigureAwait(false);
            if (Text(client, "id") != plan.ClientInternalId
                || !await ClientMatchesAsync(client, ClientFields(), plan.ClientInternalId).ConfigureAwait(false))
                throw new Failure("AdoptionMismatch");
            realmId = plan.RealmId;
            clientInternalId = plan.ClientInternalId;

            var items = new List<Transfer>();
            // Provider normalization must be observable before any mapper transfer.
            if (!plan.Brokers.IsEmpty)
            {
                var nodes = (await adminApi.ReadAsync(BrokerCollection.Path).ConfigureAwait(false))!.AsArray();
                var broker = desired.Brokers[0];
                items.Add(InspectTarget(nodes, BrokerCollection, plan.Brokers[0], BrokerFields(broker), broker));
            }
            if (!plan.Mappers.IsEmpty)
            {
                var nodes = (await adminApi.ReadAsync(MapperCollection.Path).ConfigureAwait(false))!.AsArray();
                for (var i = 0; i < plan.Mappers.Length; i++)
                    items.Add(InspectTarget(nodes, MapperCollection, plan.Mappers[i], MapperFields(desired.Mappers[i])));
            }
            return items;
        }

        /// <summary>Requires both unique lookup and unique stable ID. Accept only the exact source or destination shape.</summary>
        private Transfer InspectTarget(JsonArray nodes, ManagedCollection collection, RealmAdoptionTarget target,
            JsonObject expected, RealmReconcileBroker? broker = null)
        {
            var idKey = broker is null ? "id" : "internalId";
            if (nodes.Count(node => Text(node, idKey) == target.InternalId) > 1)
                throw new Failure("AmbiguousIdentity");
            if (collection.Find(nodes, target.Name) is not JsonObject item || Text(item, idKey) != target.InternalId
                || item["config"] is not JsonObject config)
                throw new Failure("AdoptionMismatch");

            expected[idKey] = target.InternalId;
            var fields = expected["config"]!.AsObject();
            foreach (var key in fields.Where(pair => pair.Value is null).Select(pair => pair.Key).ToArray())
                fields.Remove(key);
            if (!config.ContainsKey(OwnerKey)) fields.Remove(OwnerKey);

            if (broker is null)
            {
                if (item.ContainsKey("consentRequired")) expected["consentRequired"] = false;
                if (config.ContainsKey("introspection.token.claim")) fields["introspection.token.claim"] = "true";
            }
            else
            {
                RequireGoogleProfile(item, expected, broker);
            }

            if (!JsonNode.DeepEquals(expected, item)) throw new Failure("AdoptionMismatch");
            return new Transfer(collection.ItemPath(collection.RequireAddress(item)), item, broker);
        }

        /// <summary>Qualifies provider defaults without trusting a masked secret.</summary>
        private void RequireGoogleProfile(JsonObject item, JsonObject expected,
            RealmReconcileBroker broker)
        {
            var config = item["config"]!.AsObject();
            var fields = expected["config"]!.AsObject();
            if (!GoogleEndpointsMatch(config)
                || config[BrokerSecretField] is not JsonValue secret || !secret.TryGetValue<string>(out var value)
                || string.IsNullOrWhiteSpace(value) || CompareGoogleSecretReadback(item, broker) == SecretReadback.Mismatch)
                throw new Failure("AdoptionMismatch");
            if (config.ContainsKey("issuer")) fields["issuer"] = GoogleIssuer;
            fields[BrokerSecretField] = value;
            if (item.ContainsKey("types")) expected["types"] = new JsonArray();
            foreach (var key in OptionalFalseGoogleFlags.Where(item.ContainsKey))
                expected[key] = false;
            if (item.ContainsKey("firstBrokerLoginFlowAlias")) expected["firstBrokerLoginFlowAlias"] = "first broker login";
        }
    }
}
