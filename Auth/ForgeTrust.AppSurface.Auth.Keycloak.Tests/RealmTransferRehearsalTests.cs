using System.Text.Json;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

// protects=read-only preview, explicit one-shot authorization, original identity and verified stop
// fails_when=unreviewed writes, partial transfer, leaked bindings or unsafe retry produce a handoff
// no_claim=live lease, backup custody, human authorization, Docker, Google or consumer migration
public sealed partial class RealmAdoptionTests
{
    private static TransferReview Review => new("synthetic-operator", new string('a', 40),
        new("daemon", new("test-data", "original", "/fixture", new(1, 2, 3, 4, 5)),
            new("realm-id", "client-id", "attribute-id", "session-id", "broker-id", "subject-id"),
            Declaration.Authority, new string('b', 64), "skoolit-proof-app-user"),
        RealmTransferRehearsal.PlanHash(Plan), new string('c', 64), new string('d', 64));

    [Fact]
    public async Task OnlyAStoppedReviewedTransferEmitsThePrivateHandoff()
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var owner = new ControlledOwner(server);
        var attempt = new RealmTransferRehearsal(owner);
        var result = await attempt.ExecuteAsync(Review, Plan, Credentials, http, CancellationToken.None);
        Assert.True(owner.Stopped);
        Assert.True(result.GetProperty("stopped").GetBoolean());
        Assert.Equal(0, result.GetProperty("preflightWrites").GetInt32());
        Assert.Equal(0, result.GetProperty("incompatibleWrites").GetInt32());
        Assert.Equal("UnmanagedCollision", result.GetProperty("collision").GetString());
        Assert.Equal("Ready", result.GetProperty("adoption").GetString());
        Assert.Equal("ConfigurationObservedProviderUnverified", result.GetProperty("providerAssurance").GetString());
        Assert.Equal("subject-id", result.GetProperty("before").GetProperty("ids").GetProperty("subject").GetString());
        Assert.True(JsonElement.DeepEquals(result.GetProperty("before"), result.GetProperty("after")));
        Assert.Equal(6, owner.Observations);
        Assert.Equal(3, server.Writes.Count);
        Assert.Equal(1, owner.Consumed);
        foreach (var value in new[] { Review.Operator, Credentials.AdminPassword, Credentials.ClientSecret!,
                     Credentials.BrokerSecrets!["google"] })
            Assert.DoesNotContain(value, result.GetRawText());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            attempt.ExecuteAsync(Review, Plan, Credentials, http, CancellationToken.None));
        Assert.Equal(3, server.Writes.Count);
    }

    [Theory]
    [InlineData("unnamed")]
    [InlineData("backup")]
    [InlineData("restore")]
    [InlineData("plan")]
    [InlineData("volume")]
    [InlineData("issuer")]
    [InlineData("subject")]
    [InlineData("application")]
    [InlineData("address")]
    [InlineData("binding")]
    [InlineData("cancel")]
    [InlineData("lease")]
    [InlineData("writers")]
    [InlineData("approval")]
    [InlineData("approval-drift")]
    [InlineData("marker")]
    [InlineData("provider")]
    public async Task MissingAuthorityOrDriftNeverWrites(string fault)
    {
        using var server = new LegacyRealm();
        using var http = server.Connect();
        var original = Review.Original;
        var review = fault switch
        {
            "unnamed" => Review with { Operator = " " },
            "backup" => Review with { BackupSha256 = "" },
            "restore" => Review with { RestoreProofSha256 = Review.BackupSha256 },
            "plan" => Review with { AdoptionPlanSha256 = Review.BackupSha256 },
            "volume" => Review with { Original = original with { Volume = original.Volume with { Name = "other" } } },
            "issuer" => Review with { Original = original with { Issuer = "https://localhost:9999/realms/migration" } },
            "subject" => Review with { Original = original with { Ids = original.Ids with { Subject = "other" } } },
            "application" => Review with { Original = original with { ApplicationSubject = "other" } },
            "address" => Review with { Original = original with { Ids = original.Ids with { Broker = "other" } } },
            _ => Review
        };
        if (fault == "marker") server.Mappers[1]!["config"]![RealmAdoptionFixture.OwnerKey] = RealmAdoptionFixture.Owner;
        if (fault == "provider") server.Brokers[0]!["config"]!["issuer"] = "https://accounts.google.com/";
        var bindings = fault == "binding" ? Credentials with { AdminPassword = "*****" } : Credentials;
        var owner = new ControlledOwner(server, fault);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => new RealmTransferRehearsal(owner)
            .ExecuteAsync(review, Plan, bindings, http, new CancellationToken(fault == "cancel")));
        Assert.DoesNotContain(Credentials.AdminPassword, error.ToString());
        Assert.True(owner.Stopped);
        Assert.Empty(server.Writes);
    }

    [Theory]
    [InlineData("lost", 1)]
    [InlineData("denied", 2)]
    [InlineData("uncertain", 1)]
    [InlineData("after", 3)]
    [InlineData("stop", 3)]
    [InlineData("stop-error", 3)]
    public async Task InterruptedTransferNeverHandsOffOrRetries(string fault, int expected)
    {
        using var server = new LegacyRealm
        {
            RejectAt = fault == "denied" ? 2 : 0,
            UncertainAt = fault == "uncertain" ? 1 : 0
        };
        using var http = server.Connect();
        var owner = new ControlledOwner(server, fault);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => new RealmTransferRehearsal(owner)
            .ExecuteAsync(Review, Plan, Credentials, http, CancellationToken.None));
        Assert.Contains("inspect-before-retry", error.Message);
        Assert.DoesNotContain(Credentials.AdminPassword, error.ToString());
        Assert.True(owner.Stopped);
        Assert.Equal(1, owner.Consumed);
        Assert.Equal(expected, server.Writes.Count);
        await Assert.ThrowsAsync<InvalidDataException>(() => new RealmTransferRehearsal(owner)
            .ExecuteAsync(Review, Plan, Credentials, http, CancellationToken.None));
        Assert.Equal(expected, server.Writes.Count);
    }

    /// <summary>Simulates the external lease and durable approval store across attempts. Never opens a journal.</summary>
    private sealed class ControlledOwner(LegacyRealm server, string fault = "") : IRealmTransferOwner
    {
        internal bool Stopped { get; private set; }
        internal int Observations { get; private set; }
        internal int Consumed { get; private set; }

        public Task<TransferIdentity> VerifyAsync(TransferReview review, CancellationToken token)
        {
            Observations++;
            if (fault is "lease" or "writers") throw new InvalidOperationException(Credentials.AdminPassword);
            var changed = fault == "approval-drift" && Consumed > 0
                || fault == "lost" && server.Writes.Count == 1 || fault == "after" && server.Writes.Count == 3;
            return Task.FromResult(changed ? Review.Original with { Daemon = "different" } : Review.Original);
        }

        public Task<bool> ConsumeApprovalAsync(TransferReview review, CancellationToken token)
        {
            if (Consumed != 0 || review != Review || Observations != 2 || server.Writes.Count != 0
                || server.Requests == 0 || fault == "approval") return Task.FromResult(false);
            Consumed++;
            return Task.FromResult(true);
        }

        public Task<bool> StopAndVerifyAsync(bool transferVerified, CancellationToken token)
        {
            Stopped = true;
            if (fault == "stop-error") throw new InvalidOperationException(Credentials.AdminPassword);
            return Task.FromResult(fault != "stop");
        }
    }
}
