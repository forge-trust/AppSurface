using System.Security.Cryptography;
using System.Text.Json;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

/// <summary>Private before/after observations. Exclude the three expected managed markers and all secrets.</summary>
internal sealed record TransferIdentity(string Daemon, TransferVolume Volume, TransferIds Ids, string Issuer,
    string UnrelatedStateSha256, string ApplicationSubject)
{
    /// <summary>Matches the private combined observer's schema, including Docker's original field casing.</summary>
    internal object Projection() => new
    {
        daemon = Daemon,
        volume = Volume,
        issuer = Issuer,
        unrelatedStateSha256 = UnrelatedStateSha256,
        applicationSubject = ApplicationSubject,
        ids = new
        {
            realm = Ids.Realm,
            client = Ids.Client,
            attribute = Ids.Attribute,
            note = Ids.Note,
            broker = Ids.Broker,
            subject = Ids.Subject
        }
    };
}

/// <summary>Original internal IDs, including the account and the provider's internalId rather than its alias.</summary>
internal sealed record TransferIds(string Realm, string Client, string Attribute, string Note, string Broker, string Subject);

/// <summary>Local volume observed independently of the container's logical mount name.</summary>
internal sealed record TransferVolume(string Name, string CreatedAt, string Mountpoint, TransferRoot Root);

/// <summary>Physical root from the original, read-only volume observation.</summary>
internal sealed record TransferRoot(uint DeviceMajor, uint DeviceMinor, ulong Inode, long BirthSeconds, uint BirthNanoseconds);

/// <summary>Independent private review bound to this source, operator, plan, protected backup and restore.</summary>
/// <remarks>The plan hash covers the UTF-8 System.Text.Json default encoding of the complete nonsecret plan.
/// Never derive the plan, IDs, authorization or pins from the colliding server during this operation.</remarks>
internal sealed record TransferReview(string Operator, string SourceCommit, TransferIdentity Original,
    string AdoptionPlanSha256, string BackupSha256, string RestoreProofSha256);

/// <summary>Trusted host responsibilities for one already exclusive lease. There is no default or startup provider.</summary>
/// <remarks>The owning caller holds the lease across cold backup, isolated restore, observation and stop.
/// It retains the marker on uncertainty. A private approval record must survive restart and reject reuse.</remarks>
internal interface IRealmTransferOwner
{
    /// <summary>Check named authority, stopped competing writers, original owner and stamp, protected backup,
    /// isolated restore proof for those exact bytes and current lease. Return a fresh independent read.</summary>
    Task<TransferIdentity> VerifyAsync(TransferReview review, CancellationToken token);

    /// <summary>Consume separate, explicit one-use approval for this exact review after successful preview.
    /// Reject absent, expired, previously dispatched or uncertain authority, including across process loss.</summary>
    Task<bool> ConsumeApprovalAsync(TransferReview review, CancellationToken token);

    /// <summary>Stop this owner's workloads even on failure. Recheck inventory and the physical volume
    /// within the supplied deadline. Retain the marker if dispatch began without verified readback.</summary>
    /// <remarks>Check <paramref name="token"/> for cancellation immediately before clearing ownership,
    /// after the last await. Retain the marker if the deadline expired, even if the stop later succeeds.</remarks>
    Task<bool> StopAndVerifyAsync(bool transferVerified, CancellationToken token);
}

/// <summary>One-shot test operator for an unmarked confidential realm with two mappers and one Google broker.</summary>
/// <remarks>Use only a pinned, redirect-free loopback transport from the exclusive owner. The receipt contains
/// private identity observations. Only hashes and outcome codes belong in shareable evidence.</remarks>
internal sealed class RealmTransferRehearsal(IRealmTransferOwner owner)
{
    private int started;

    /// <summary>Computes the independent plan review pin without including execution credentials.</summary>
    internal static string PlanHash(RealmAdoptionPlan plan) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan)));

    /// <summary>Preflight, require separate approval, transfer once, read back, then verify stop before returning.
    /// Any failure denies handoff. Inspect the retained owner and original targets before a new review.</summary>
    internal async Task<JsonElement> ExecuteAsync(TransferReview review, RealmAdoptionPlan plan,
        RealmReconcileCredentials bindings, HttpClient pinned, CancellationToken token)
    {
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("Review already attempted.");
        var stage = "review";
        var transferVerified = false;
        bool stopped;
        JsonElement receipt;
        try
        {
            ValidateReview(review, plan, bindings);
            var before = await ObserveAsync(review, token);
            stage = "preflight";
            using var guard = new TransferGuard(pinned, this, review, plan);
            using var http = new HttpClient(guard, disposeHandler: false) { BaseAddress = pinned.BaseAddress };
            var preview = await RealmReconciler.PreflightAdoptionAsync(http, plan, bindings, token);
            Require(preview is { Ready: false, Code: "AdoptionPreflightPassed", Writes: 0, DesiredDeclarationSha256: null });
            var incompatible = await RealmReconciler.PreflightAdoptionAsync(http, plan with
            {
                RealmId = plan.RealmId == "mismatch" ? "other" : "mismatch"
            }, bindings, token);
            Require(incompatible is { Code: "AdoptionMismatch", Writes: 0 });
            // Even ordinary reconciliation cannot dispatch an Admin write through the disarmed guard.
            foreach (var selection in new[] { plan.Reviewed.Mappers[..1], plan.Reviewed.Mappers[1..], [] })
            {
                var collision = await RealmReconciler.ReconcileAsync(http,
                    plan.Reviewed with { Mappers = selection }, bindings, token);
                Require(collision is { Code: "UnmanagedCollision", Writes: 0 }
                    && collision.Stage == (selection.IsEmpty ? "broker-reconcile" : "mapper-reconcile"));
            }

            stage = "approval";
            await ObserveAsync(review, token);
            token.ThrowIfCancellationRequested();
            Require(await owner.ConsumeApprovalAsync(review, token));
            stage = "inspect-before-retry";
            guard.Arm();
            var result = await RealmReconciler.AdoptAsync(http, plan, bindings, token);
            Require(result is
            {
                Ready: true, Code: "Ready", Writes: 3, UnknownWrites: 0,
                ProviderAssurance: "ConfigurationObservedProviderUnverified"
            }
                && result.RealmId == plan.RealmId && result.ClientInternalId == plan.ClientInternalId
                && IsHash(result.DesiredDeclarationSha256));
            var after = await ObserveAsync(review, token);
            token.ThrowIfCancellationRequested();
            receipt = JsonSerializer.SerializeToElement(new
            {
                sourceCommit = review.SourceCommit,
                backupSha256 = review.BackupSha256,
                restoreProofSha256 = review.RestoreProofSha256,
                adoptionPlanSha256 = review.AdoptionPlanSha256,
                before = before.Projection(),
                after = after.Projection(),
                collision = "UnmanagedCollision",
                incompatibleWrites = incompatible.Writes,
                preflight = preview.Code,
                preflightWrites = preview.Writes,
                adoption = result.Code,
                managedSha256 = result.DesiredDeclarationSha256,
                providerAssurance = result.ProviderAssurance,
                stopped = true
            });
            transferVerified = true;
        }
        catch (Exception)
        {
            // Do not propagate transport, owner or binding details.
            throw new InvalidDataException($"Transfer blocked at {stage}. Inspect the retained evidence.");
        }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                stopped = await owner.StopAndVerifyAsync(transferVerified, deadline.Token)
                    .WaitAsync(deadline.Token) && !deadline.IsCancellationRequested;
            }
            catch (Exception)
            {
                stopped = false;
            }
            if (!stopped) throw new InvalidDataException($"Stop unverified at {stage}. Retain ownership and inspect.");
        }
        return receipt;
    }

    private async Task<TransferIdentity> ObserveAsync(TransferReview review, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var actual = await owner.VerifyAsync(review, token);
        Require(actual == review.Original);
        return actual;
    }

    private static bool IsHash(string? value, int length = 64) =>
        value?.Length == length && value.Any(c => c != '0') && value.All(char.IsAsciiHexDigitLower);

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException();
    }

    /// <summary>Check the named operator, nonsecret pins, original addresses and private admin binding
    /// before cold preparation. Repeat immediately before preflight. This check grants no authority.</summary>
    internal static void ValidateReview(TransferReview review, RealmAdoptionPlan plan, RealmReconcileCredentials bindings)
    {
        var original = review.Original;
        var ids = original.Ids;
        Require(!string.IsNullOrWhiteSpace(review.Operator) && !string.IsNullOrWhiteSpace(original.Daemon)
            && IsHash(review.SourceCommit, 40) && IsHash(review.BackupSha256) && IsHash(review.RestoreProofSha256)
            && review.BackupSha256 != review.RestoreProofSha256 && IsHash(original.UnrelatedStateSha256)
            && review.AdoptionPlanSha256 == PlanHash(plan)
            && original.Volume is { Mountpoint: ['/', ..], Root: { Inode: > 0, BirthSeconds: > 0, BirthNanoseconds: < 1000000000 } }
            && !string.IsNullOrWhiteSpace(original.Volume.Name) && !string.IsNullOrWhiteSpace(original.Volume.CreatedAt)
            && original.Issuer == plan.Reviewed.Authority && original.ApplicationSubject == "skoolit-proof-app-user"
            && ids.Subject is { Length: > 0 and <= 128 } && ids.Subject.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            && ids.Realm == plan.RealmId && ids.Client == plan.ClientInternalId
            && plan.Mappers is [{ Name: "skoolit app user id" }, { Name: "skoolit identity provider alias" }]
            && ids.Attribute == plan.Mappers[0].InternalId && ids.Note == plan.Mappers[1].InternalId
            && plan.Brokers is [{ Name: "google" }] && ids.Broker == plan.Brokers[0].InternalId
            && !string.IsNullOrWhiteSpace(bindings.AdminPassword) && bindings.AdminPassword.Any(c => c != '*'));
    }

    /// <summary>Allow only reads and authentication until explicit approval. Recheck the owner at each
    /// original PUT address and never dispatch a second write after an uncertain response.</summary>
    private sealed class TransferGuard(HttpClient pinned, RealmTransferRehearsal rehearsal,
        TransferReview review, RealmAdoptionPlan plan) : HttpMessageHandler
    {
        private Queue<string>? targets;

        internal void Arm()
        {
            var realm = "/admin/realms/" + Uri.EscapeDataString(plan.Reviewed.Realm);
            var models = realm + "/clients/" + plan.ClientInternalId + "/protocol-mappers/models/";
            targets = new([realm + "/identity-provider/instances/google",
                models + plan.Mappers[0].InternalId, models + plan.Mappers[1].InternalId]);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            try
            {
                var uri = request.RequestUri!;
                Require(uri.GetLeftPart(UriPartial.Authority) == pinned.BaseAddress!.GetLeftPart(UriPartial.Authority));
                var put = request.Method == HttpMethod.Put;
                if (put)
                {
                    Require(targets?.Dequeue() == uri.PathAndQuery);
                    await rehearsal.ObserveAsync(review, token);
                }
                else Require(request.Method == HttpMethod.Get || request.Method == HttpMethod.Post
                    && uri.PathAndQuery == "/realms/master/protocol/openid-connect/token");

                using var copy = new HttpRequestMessage(request.Method, uri) { Content = request.Content };
                copy.Headers.Authorization = request.Headers.Authorization;
                var response = await pinned.SendAsync(copy, HttpCompletionOption.ResponseHeadersRead, token);
                if (put && !response.IsSuccessStatusCode) targets = null;
                return response;
            }
            catch
            {
                targets = null;
                throw;
            }
        }
    }
}
