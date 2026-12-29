using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Auth.Keycloak;
using ForgeTrust.AppSurface.Auth.Keycloak.Tests;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests.LeasedRealmTransfer;
using static ForgeTrust.AppSurface.Testing.TestPathUtils;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

// protects=exclusive cold backup, independent restore, exact declaration and one dispatch under the real local lease
// fails_when=drift, unverified stop or reuse releases the public graph or writes beyond the reviewed addresses
// no_claim=real operator approval, Docker, H2 restore, provider authentication, actual database or public launch
[SupportedOSPlatform("macos")]
public sealed class LeasedRealmTransferTests : IDisposable
{
    private readonly TempDirectory folder = new();
    private string Root => ResolveDirectoryAliases(folder.Path);
    private readonly RealmReconcileCredentials bindings = RealmAdoptionFixture.Bind(
        RealmAdoptionFixture.NewSecret(), RealmAdoptionFixture.NewSecret(), RealmAdoptionFixture.NewSecret());
    private readonly RealmAdoptionPlan plan;
    private readonly JsonObject data;
    private readonly TransferReview review;
    private readonly LeasedRealmTransfer fixture;

    public LeasedRealmTransferTests()
    {
        var publicBytes = ReviewedProfile.Initial().ValidateAndSerialize();
        var desired = JsonSerializer.Deserialize<RealmReconcileDesired>(publicBytes.Span)!;
        plan = new(desired, "realm-id", "client-id",
            [new("skoolit app user id", "attribute-id"), new("skoolit identity provider alias", "session-id")],
            [new("google", "broker-id")]);
        using var legacy = new SyntheticRealm(desired, bindings);
        legacy.CurrentRealm["realm"] = "skoolit";
        legacy.CurrentRealm["loginTheme"] = "harbor";
        legacy.ClientData["clientId"] = "skoolit-web";
        legacy.ClientData["webOrigins"] = JsonSerializer.SerializeToNode(desired.WebOrigins);
        legacy.ClientData["redirectUris"] = JsonSerializer.SerializeToNode(desired.RedirectUris);
        legacy.ClientData["attributes"]!["post.logout.redirect.uris"] = string.Join("##", desired.PostLogoutRedirectUris);
        legacy.Brokers[0]!.AsObject().Remove("displayName");
        legacy.Brokers[0]!["config"]!["clientId"] = "synthetic-proof-client";
        data = legacy.Data;
        data["issuer"] = "https://localhost:8443/realms/skoolit";
        data["user"] = new JsonObject { ["id"] = "seeded-user-id", ["applicationSubject"] = "skoolit-proof-app-user" };
        var original = JsonSerializer.SerializeToUtf8Bytes(data);
        review = new("synthetic-operator", new string('f', 40), Observe(data, InitialStamp),
            RealmTransferRehearsal.PlanHash(plan), Hash(original), RestorePin(original, "AdoptionPreflightPassed"));
        fixture = new(Root, review, data);
    }

    public void Dispose() => folder.Dispose();

    [MacOSArm64Fact]
    public async Task ColdRestoreAndStoppedTransferPreserveTheOriginalForOrdinaryReconciliation()
    {
        var events = new List<string>();
        fixture.AfterBackup = () => CheckLease("cold");
        fixture.AfterDispatch = () =>
        {
            CheckLease("dispatch");
            Assert.Empty(fixture.Server!.Writes);
            Assert.True(File.Exists(PathUnder(Root, Custody, Spent)));
        };
        fixture.BeforeStopVerification = () => CheckLease("stop");
        var receipt = await ExecuteAsync();
        Assert.Equal(["cold", "dispatch", "stop"], events);
        Assert.True(fixture.Server!.Stopped);
        Assert.Equal(3, fixture.Server.Writes.Count);
        Assert.True(receipt.GetProperty("stopped").GetBoolean());
        Assert.Equal(review.BackupSha256, receipt.GetProperty("backupSha256").GetString());
        Assert.Equal(review.RestoreProofSha256, receipt.GetProperty("restoreProofSha256").GetString());
        Assert.Equal(0, receipt.GetProperty("preflightWrites").GetInt32());
        Assert.Equal(0, receipt.GetProperty("incompatibleWrites").GetInt32());
        Assert.Equal("UnmanagedCollision", receipt.GetProperty("collision").GetString());
        Assert.True(JsonElement.DeepEquals(receipt.GetProperty("before"), receipt.GetProperty("after")));
        var cold = File.ReadAllBytes(PathUnder(Root, Custody, Backup));
        Assert.Equal(cold, File.ReadAllBytes(PathUnder(Root, Isolation, Restore)));
        Assert.Equal(review.BackupSha256, Hash(cold));
        Assert.NotEqual(review.BackupSha256, Hash(JsonSerializer.SerializeToUtf8Bytes(data)));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(PathUnder(Root, Custody, Backup)));
        foreach (var secret in new[] { bindings.AdminPassword, bindings.ClientSecret!, bindings.BrokerSecrets!["google"] })
        {
            Assert.DoesNotContain(secret, receipt.GetRawText());
            Assert.DoesNotContain(secret, System.Text.Encoding.UTF8.GetString(cold));
        }

        using var next = Acquire();
        Assert.False(next.HasActive);
        using var restart = new SyntheticRealm(plan.Reviewed, bindings, data);
        using var http = restart.Connect();
        var ordinary = await RealmReconciler.ReconcileAsync(http, plan.Reviewed, bindings, CancellationToken.None);
        Assert.True(ordinary.Ready);
        Assert.Equal(receipt.GetProperty("managedSha256").GetString(), ordinary.DesiredDeclarationSha256);
        Assert.Equal(Hash(ReviewedProfile.Initial().ValidateAndSerialize().ToArray()), ordinary.DesiredDeclarationSha256);
        Assert.Equal(review.Original, Observe(restart.Data, InitialStamp));

        void CheckLease(string phase)
        {
            Assert.Equal("Contention", Assert.Throws<QualifiedOwnershipFailure>(Acquire).Kind);
            events.Add(phase);
        }
    }

    [MacOSArm64Theory]
    [InlineData("absent")]
    [InlineData("unnamed")]
    [InlineData("operator")]
    [InlineData("source")]
    [InlineData("writer")]
    [InlineData("volume")]
    [InlineData("address")]
    [InlineData("retained")]
    public async Task UnreviewedAttemptCannotBeginBackup(string fault)
    {
        var submitted = review;
        var requested = plan;
        var attempt = fixture;
        switch (fault)
        {
            case "absent": attempt = new(Root, null, data); break;
            case "unnamed":
                submitted = review with { Operator = " " };
                attempt = new(Root, submitted, data);
                break;
            case "operator": submitted = review with { Operator = "different" }; break;
            case "source": submitted = review with { SourceCommit = new string('a', 40) }; break;
            case "writer": fixture.OtherWriter = true; break;
            case "volume": fixture.Stamp = Replacement; break;
            case "address": requested = plan with { ClientInternalId = "other" }; break;
            case "retained":
                using (var previous = Acquire()) previous.WriteNewActive("{}"u8.ToArray());
                break;
        }
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            attempt.ExecuteAsync(submitted, requested, bindings, CancellationToken.None));
        Assert.Null(attempt.Server);
        Assert.False(File.Exists(PathUnder(Root, Custody, Backup)));
        using var lease = Acquire();
        Assert.Equal(fault == "retained", lease.HasActive);
    }

    [MacOSArm64Theory]
    [InlineData("backup")]
    [InlineData("restore")]
    [InlineData("changed-source")]
    [InlineData("incompatible")]
    public async Task ColdCopyOrRestoreFailureRetainsTheMarkerWithoutDispatch(string fault)
    {
        if (fault == "backup") fixture.AfterBackup = () => File.WriteAllText(PathUnder(Root, Custody, Backup), "{}");
        if (fault == "changed-source") fixture.AfterBackup = () => data["issuer"] = "changed";
        var expected = fault == "restore" ? review with { RestoreProofSha256 = new string('a', 64) } : review;
        if (fault == "incompatible")
        {
            data["realm"]!["registrationAllowed"] = true;
            var changed = JsonSerializer.SerializeToUtf8Bytes(data);
            expected = review with
            {
                Original = Observe(data, InitialStamp),
                BackupSha256 = Hash(changed),
                RestoreProofSha256 = RestorePin(changed, "AdoptionPreflightPassed")
            };
        }
        var attempt = fault is "restore" or "incompatible" ? new LeasedRealmTransfer(Root, expected, data) : fixture;
        await Assert.ThrowsAsync<InvalidDataException>(() => attempt.ExecuteAsync(expected, plan, bindings, CancellationToken.None));
        Assert.Null(attempt.Server);
        Assert.False(File.Exists(PathUnder(Root, Custody, Spent)));
        using var lease = Acquire();
        Assert.True(lease.HasActive);
    }

    [MacOSArm64Theory]
    [InlineData("writer", 0)]
    [InlineData("backup", 0)]
    [InlineData("restore", 0)]
    [InlineData("spent", 0)]
    [InlineData("early-marker", 0)]
    [InlineData("subject", 0)]
    [InlineData("unrelated", 1)]
    [InlineData("volume", 3)]
    [InlineData("stop", 3)]
    [InlineData("marker", 3)]
    [InlineData("late-drift", 3)]
    [InlineData("late-marker", 3)]
    public async Task UncertainDispatchCannotHandOffOrReenter(string fault, int writes)
    {
        fixture.AfterDispatch = () =>
        {
            switch (fault)
            {
                case "writer": fixture.OtherWriter = true; break;
                case "backup": File.WriteAllText(PathUnder(Root, Custody, Backup), "{}"); break;
                case "restore": File.WriteAllText(PathUnder(Root, Isolation, Restore), "{}"); break;
                case "spent": File.WriteAllText(PathUnder(Root, Custody, Spent), "{}"); break;
                case "early-marker": data["brokers"]![0]!["config"]![RealmAdoptionFixture.OwnerKey] = RealmAdoptionFixture.Owner; break;
                case "subject": data["user"]!["id"] = "replacement"; break;
                case "unrelated": fixture.Server!.AfterPut = _ => data["client"]!["attributes"]!["unrelated"] = "drift"; break;
            }
        };
        fixture.BeforeStopVerification = () =>
        {
            if (fault == "volume") fixture.Stamp = Replacement;
            if (fault == "stop") fixture.StopConfirmed = false;
            if (fault == "late-drift") data["user"]!["applicationSubject"] = "changed";
            if (fault == "late-marker") data["mappers"]![1]!["config"]![RealmAdoptionFixture.OwnerKey] = "other";
            if (fault == "marker") File.WriteAllText(Directory.GetFiles(Root, "active.json", SearchOption.AllDirectories).Single(), "{}");
        };
        await Assert.ThrowsAsync<InvalidDataException>(ExecuteAsync);
        Assert.True(fixture.Server!.Stopped);
        Assert.Equal(writes, fixture.Server.Writes.Count);
        Assert.True(File.Exists(PathUnder(Root, Custody, Spent)));
        using (var lease = Acquire()) Assert.True(lease.HasActive);
        await Assert.ThrowsAsync<InvalidDataException>(ExecuteAsync);
        Assert.Equal(writes, fixture.Server.Writes.Count);
    }

    [MacOSArm64Fact]
    public async Task CancellationBeforeReservationLeavesNoMarkerOrBackup()
    {
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fixture.ExecuteAsync(review, plan, bindings, new CancellationToken(canceled: true)));
        Assert.False(File.Exists(PathUnder(Root, Custody, Backup)));
        using var lease = Acquire();
        Assert.False(lease.HasActive);
    }

    [MacOSArm64Fact]
    public async Task CancellationDuringColdRestoreRetainsOwnershipWithoutSpendingTheReview()
    {
        using var cancellation = new CancellationTokenSource();
        fixture.AfterBackup = cancellation.Cancel;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ExecuteAsync(review, plan, bindings, cancellation.Token));
        Assert.Null(fixture.Server);
        Assert.True(File.Exists(PathUnder(Root, Custody, Backup)));
        Assert.False(File.Exists(PathUnder(Root, Custody, Spent)));
        using var lease = Acquire();
        Assert.True(lease.HasActive);
    }

    [MacOSArm64Fact]
    public async Task CancellationAfterDispatchStopsTheServerAndRetainsOwnershipWithoutWriting()
    {
        using var cancellation = new CancellationTokenSource();
        fixture.AfterDispatch = cancellation.Cancel;
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ExecuteAsync(review, plan, bindings, cancellation.Token));
        Assert.True(fixture.Server!.Stopped);
        Assert.Empty(fixture.Server.Writes);
        Assert.True(File.Exists(PathUnder(Root, Custody, Spent)));
        using var lease = Acquire();
        Assert.True(lease.HasActive);
    }

    [MacOSArm64Fact]
    public async Task NewOwnerCannotSpendTheSameAuthorityAfterCleanStop()
    {
        await ExecuteAsync();
        using (var lease = Acquire()) Assert.False(lease.HasActive);
        var replay = new LeasedRealmTransfer(Root, review, data);
        await Assert.ThrowsAsync<InvalidDataException>(() => replay.ExecuteAsync(review, plan, bindings, CancellationToken.None));
        Assert.Null(replay.Server);
        using var unchanged = Acquire();
        Assert.False(unchanged.HasActive);
    }

    private static TransferVolume Replacement => InitialStamp with { Root = InitialStamp.Root with { Inode = 99 } };
    private Task<JsonElement> ExecuteAsync() => fixture.ExecuteAsync(review, plan, bindings, CancellationToken.None);
    private SupervisedVolumeLease Acquire() => SupervisedVolumeLease.Acquire(Root, Daemon, Volume);
}
