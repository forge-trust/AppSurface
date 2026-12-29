using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Auth.Keycloak;
using ForgeTrust.AppSurface.Auth.Keycloak.Tests;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

/// <summary>Synthetic, offline operator. The caller supplies a private test root, an independent review
/// and a stopped JSON fixture. No endpoint, process, volume or approval store can be supplied.</summary>
/// <remarks>One root represents one synthetic daemon and volume. A retained active marker blocks entry.
/// The spent record fences retries across lease reacquisition even when no PUT reached the server.</remarks>
internal sealed class LeasedRealmTransfer(string root, TransferReview? authority, JsonObject data)
{
    private TransferReview? Authority { get; } = authority;
    internal const string Daemon = "synthetic-daemon";
    internal const string Volume = "synthetic-keycloak";
    internal const string Backup = "backup.json";
    internal const string Restore = "restore.json";
    internal const string Spent = "spent.json";
    internal const string Custody = "synthetic-custody";
    internal const string Isolation = "isolated-restore";

    // The fixture's inventory is independent of the transfer request.
    internal TransferVolume Stamp { get; set; } = InitialStamp;
    internal static TransferVolume InitialStamp => new(Volume, "original", "/fixture", new(1, 2, 3, 4, 5));
    internal bool OtherWriter { get; set; }
    internal bool StopConfirmed { get; set; } = true;
    internal SyntheticRealm? Server { get; private set; }
    internal Action? AfterBackup { get; set; }
    internal Action? AfterDispatch { get; set; }
    internal Action? BeforeStopVerification { get; set; }

    /// <summary>Reserve before cold copy. Restore into separate private storage and verify through a
    /// different handler before opening the original. Only the stopped operator may return a receipt.</summary>
    /// <remarks>Cancellation observed before reservation leaves no active marker. Cancellation during
    /// cold restore retains the marker without spending the review or opening the original. Once open,
    /// the operator independently verifies stop and retains ownership for any unverified dispatch.</remarks>
    internal async Task<JsonElement> ExecuteAsync(TransferReview review, RealmAdoptionPlan plan,
        RealmReconcileCredentials bindings, CancellationToken token)
    {
        RealmTransferRehearsal.ValidateReview(review, plan, bindings);
        using var lease = SupervisedVolumeLease.Acquire(root, Daemon, Volume);
        using var files = new QualifiedLeaseDirectory(root, Custody);
        if (lease.HasActive || files.Exists(Spent) || OtherWriter || review != Authority
            || review.Original.Daemon != Daemon || review.Original.Volume != Stamp)
            throw new InvalidDataException("Unverified synthetic owner or review.");

        token.ThrowIfCancellationRequested();
        lease.WriteNewActive(JsonSerializer.SerializeToUtf8Bytes(new { attempt = Guid.NewGuid() }));
        using var isolated = new QualifiedLeaseDirectory(root, Isolation);
        await VerifyColdRestoreAsync(files, isolated, review, plan, bindings, token);
        lease.VerifyActiveUnchanged();
        if (OtherWriter || Stamp != review.Original.Volume || Hash(JsonSerializer.SerializeToUtf8Bytes(data)) != review.BackupSha256)
            throw new InvalidDataException("Cold source changed.");

        using var server = Server = new SyntheticRealm(plan.Reviewed, bindings, data);
        using var transport = server.Connect();
        var owner = new Owner(this, lease, files, isolated, server);
        return await new RealmTransferRehearsal(owner).ExecuteAsync(review, plan, bindings, transport, token);
    }

    private async Task VerifyColdRestoreAsync(QualifiedLeaseDirectory files, QualifiedLeaseDirectory isolated,
        TransferReview review, RealmAdoptionPlan plan, RealmReconcileCredentials bindings, CancellationToken token)
    {
        var backup = JsonSerializer.SerializeToUtf8Bytes(data);
        files.WriteNew(Backup, backup);
        AfterBackup?.Invoke();
        var cold = files.Read(Backup).Bytes;
        if (Hash(cold) != review.BackupSha256 || !cold.AsSpan().SequenceEqual(backup))
            throw new InvalidDataException("Backup mismatch.");

        isolated.WriteNew(Restore, cold);
        var restored = isolated.Read(Restore).Bytes;
        using var copy = new SyntheticRealm(plan.Reviewed, bindings, JsonNode.Parse(restored)!.AsObject());
        using var http = copy.Connect();
        var preview = await RealmReconciler.PreflightAdoptionAsync(http, plan, bindings, token);
        if (preview is not { Ready: false, Code: "AdoptionPreflightPassed", Writes: 0 }
            || copy.Writes.Count != 0 || !restored.AsSpan().SequenceEqual(cold)
            || Observe(copy.Data, Stamp) != review.Original
            || RestorePin(restored, preview.Code) != review.RestoreProofSha256)
            throw new InvalidDataException("Isolated restore failed.");
    }

    /// <summary>Pin the restored bytes and the isolated preview's result separately from the cold file.</summary>
    internal static string RestorePin(byte[] restored, string code) =>
        Hash(JsonSerializer.SerializeToUtf8Bytes(new { restoredSha256 = Hash(restored), code }));

    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Read the actual fixture, including unrelated fields. Exclude only the three transferred markers.</summary>
    internal static TransferIdentity Observe(JsonObject state, TransferVolume stamp)
    {
        var snapshot = state.DeepClone().AsObject();
        var mappers = snapshot["mappers"]!;
        var broker = snapshot["brokers"]![0]!;
        foreach (var item in new[] { broker, mappers[0]!, mappers[1]! })
            item["config"]!.AsObject().Remove(RealmAdoptionFixture.OwnerKey);
        var ids = new TransferIds(snapshot["realm"]!["id"]!.GetValue<string>(), snapshot["client"]!["id"]!.GetValue<string>(),
            mappers[0]!["id"]!.GetValue<string>(), mappers[1]!["id"]!.GetValue<string>(),
            broker["internalId"]!.GetValue<string>(), snapshot["user"]!["id"]!.GetValue<string>());
        return new(Daemon, stamp, ids, snapshot["issuer"]!.GetValue<string>(),
            Hash(JsonSerializer.SerializeToUtf8Bytes(snapshot)), snapshot["user"]!["applicationSubject"]!.GetValue<string>());
    }

    /// <summary>Keep the native lease and private storage open through the final inventory check.</summary>
    private sealed class Owner(LeasedRealmTransfer fixture, SupervisedVolumeLease lease, QualifiedLeaseDirectory files,
        QualifiedLeaseDirectory isolated, SyntheticRealm server) : IRealmTransferOwner
    {
        private byte[]? dispatch;

        public Task<TransferIdentity> VerifyAsync(TransferReview review, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            VerifyCustody(review);
            if (server.Stopped) throw new InvalidDataException("Stopped server.");
            return Task.FromResult(Observe(server.Data, fixture.Stamp));
        }

        public Task<bool> ConsumeApprovalAsync(TransferReview review, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (dispatch is not null || server.Writes.Count != 0) return Task.FromResult(false);
            VerifyCustody(review);
            dispatch = JsonSerializer.SerializeToUtf8Bytes(new { reviewSha256 = Hash(JsonSerializer.SerializeToUtf8Bytes(review)) });
            files.WriteNew(Spent, dispatch);
            fixture.AfterDispatch?.Invoke();
            return Task.FromResult(true);
        }

        public Task<bool> StopAndVerifyAsync(bool transferVerified, CancellationToken token)
        {
            using var deadline = new SupervisedKeycloakStopDeadline(token);
            server.Dispose();
            fixture.BeforeStopVerification?.Invoke();
            deadline.ThrowIfExpired();
            var review = fixture.Authority!;
            VerifyCustody(review);
            if (!server.Stopped || !fixture.StopConfirmed || Observe(server.Data, fixture.Stamp) != review.Original)
                return Task.FromResult(false);
            if (dispatch is null || transferVerified) lease.ClearActive(deadline);
            return Task.FromResult(true);
        }

        private void VerifyCustody(TransferReview review)
        {
            lease.VerifyActiveUnchanged();
            files.VerifyAnchor();
            isolated.VerifyAnchor();
            // Observe deliberately excludes these fields. Verify the exact broker/attribute/note prefix
            // independently, including the last interval between readback and verified stop.
            JsonNode[] targets = [server.Brokers[0]!, server.Mappers[0]!, server.Mappers[1]!];
            for (var i = 0; i < targets.Length; i++)
            {
                var config = targets[i]["config"]!.AsObject();
                if (i < server.Writes.Count
                    ? config[RealmAdoptionFixture.OwnerKey]?.GetValue<string>() != RealmAdoptionFixture.Owner
                    : config.ContainsKey(RealmAdoptionFixture.OwnerKey))
                    throw new InvalidDataException("Unexpected transfer marker.");
            }
            if (fixture.OtherWriter || review != fixture.Authority
                || Hash(files.Read(Backup).Bytes) != review.BackupSha256
                || Hash(isolated.Read(Restore).Bytes) != review.BackupSha256
                || dispatch is not null && !files.Read(Spent).Bytes.AsSpan().SequenceEqual(dispatch))
                throw new InvalidDataException("Lost synthetic custody.");
        }
    }
}
