using System.Text;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

public sealed partial class AlpineResolutionTests
{
    /// <summary>Reject malformed policy bytes before considering a local snapshot.</summary>
    [Fact]
    public void PolicyReaderRejectsNullRulesAndNoncanonicalRepositoryUris()
    {
        using var fixture = new Candidate(repository);
        var json = Encoding.UTF8.GetString(fixture.Update.Write());
        var packages = json.IndexOf("\"packages\":", StringComparison.Ordinal);
        Assert.True(packages >= 0);
        var nullRule = json[..packages] + "\"packages\":[null]}";
        var invalidRule = Assert.Throws<KeycloakSecurityException>(() =>
            RuntimeUpdatePolicy.Read(Encoding.UTF8.GetBytes(nullRule)));
        Assert.Equal(KeycloakFailureCode.Invalid, invalidRule.Code);

        var noncanonicalUri = json.Replace("https://fixtures.example/", "https://FIXTURES.example/", StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => RuntimeUpdatePolicy.Read(Encoding.UTF8.GetBytes(noncanonicalUri)));
    }

    /// <summary>The key name can contain Alpine punctuation but cannot exceed the policy's filename bound.</summary>
    [Fact]
    public void KeyNameAndSignaturePolicyRoundTripAtBoundary()
    {
        using var fixture = new Candidate(repository);
        var name = "fixture-owner_2@example.rsa.pub".PadLeft(128, 'a');
        foreach (var algorithm in new[] { "RSA", "RSA256", "RSA512" })
        {
            var policy = fixture.Update with { SigningKeyName = name, Algorithm = algorithm };
            Assert.Equal(policy.Write(), RuntimeUpdatePolicy.Read(policy.Write()).Write());
            var longer = policy with { SigningKeyName = "x" + name };
            Assert.Equal(KeycloakFailureCode.Invalid, Assert.Throws<KeycloakSecurityException>(() => longer.Write()).Code);
        }
    }

    /// <summary>A separately pinned policy must still match the seed, signing key and exact index location.</summary>
    [Fact]
    public async Task PolicyAndAcquisitionMustAgreeWithSeed()
    {
        using var fixture = new Candidate(repository);
        var update = fixture.Update;
        RuntimeUpdatePolicy[] mismatches =
        [
            update with { SeedRecipeSha256 = new string('a', 64) },
            update with { SigningFingerprint = new string('b', 64) },
            update with { Repository = update.Repository.Replace("fixtures.example", "mirror.example", StringComparison.Ordinal) }
        ];
        foreach (var policy in mismatches)
        {
            var state = fixture.State with { IndexUri = policy.Repository + "APKINDEX.tar.gz" };
            var trust = fixture.Approve(policy) with { PermittedHttpsOrigins = ["https://fixtures.example/", "https://mirror.example/"] };
            var failure = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve(policy, state, trust));
            Assert.Equal(KeycloakFailureCode.ProvenanceRejected, failure.Code);
        }
        await RejectReceipt(null!);
        await RejectReceipt(fixture.State with { SnapshotDigest = new string('A', 64) });
        await RejectReceipt(fixture.State with { AcquiredUtc = fixture.State.AcquiredUtc.ToOffset(TimeSpan.FromHours(1)) });

        async Task RejectReceipt(RuntimeUpdateState state)
        {
            var failure = await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
                KeycloakSecurity.ResolveRuntimePackagesAsync(fixture.Seed, fixture.Trust, fixture.Inputs, update, state));
            Assert.Equal(KeycloakFailureCode.ProvenanceRejected, failure.Code);
        }
    }

    /// <summary>Subsequent receipts require the complete six floors. First-use receipts carry no previous state.</summary>
    [Fact]
    public async Task AcceptedHistoryRequiresACompleteCanonicalFloorSet()
    {
        using var fixture = new Candidate(repository);
        var candidate = await fixture.Resolve();
        using var plan = await KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, fixture.Path("snapshot"));
        var accepted = fixture.AcceptedState(candidate, plan);
        var complete = accepted.HighWater;
        var replay = await fixture.Resolve(state: accepted);
        Assert.Equal<KeycloakMaterialReference>(candidate.Recipe.MaterialReferences, replay.Recipe.MaterialReferences);
        Assert.Equal(KeycloakCanonicalJson.Write(candidate.Recipe), KeycloakCanonicalJson.Write(replay.Recipe));
        RuntimeUpdateState[] invalidStates =
        [
            accepted with { HighWater = null! },
            accepted with { PreviousReceiptDigest = null },
            accepted with { PreviousReceiptDigest = new string('A', 64) },
            accepted with { HighWater = complete.Remove("zlib") },
            accepted with { HighWater = complete.Add("unmanaged", "1.0-r0") },
            accepted with { HighWater = complete.SetItem("busybox", "not-an-apk-version") },
            accepted with { FirstUse = true, HighWater = complete },
            fixture.State with { HighWater = complete },
            fixture.State with { PreviousReceiptDigest = accepted.PreviousReceiptDigest }
        ];

        foreach (var state in invalidStates)
        {
            var failure = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve(state: state));
            Assert.Equal(KeycloakFailureCode.Conflict, failure.Code);
            Assert.Equal(KeycloakSafePhase.Acquisition, failure.Phase);
            Assert.Contains("protected accepted receipt", failure.NextAction, StringComparison.Ordinal);
        }
    }

    /// <summary>Enforce both material and host binding bounds for fixed materials and rolling inputs.</summary>
    [Theory]
    [InlineData("missing-binding", KeycloakFailureCode.MaterialUnavailable)]
    [InlineData("wrong-path", KeycloakFailureCode.DigestMismatch)]
    [InlineData("short-bound", KeycloakFailureCode.DigestMismatch)]
    [InlineData("overdeclared-bound", KeycloakFailureCode.DigestMismatch)]
    [InlineData("symbolic-link", KeycloakFailureCode.DigestMismatch)]
    [InlineData("short-bound", KeycloakFailureCode.DigestMismatch, "frontend-bytes")]
    [InlineData("overdeclared-bound", KeycloakFailureCode.DigestMismatch, "frontend-bytes")]
    public async Task ResolutionRejectsInvalidLocalBinding(string mutation, KeycloakFailureCode expected, string id = "apk-index")
    {
        using var fixture = new Candidate(repository);
        var binding = Assert.Single(fixture.Inputs.LocalInputs, input => input.MaterialId == id);
        var changed = mutation switch
        {
            "missing-binding" => binding with { MaterialId = "apk-index-alias" },
            "wrong-path" => binding with { LocalPath = fixture.Path("apk-busybox") },
            "short-bound" => binding with { MaxBytes = new FileInfo(binding.LocalPath).Length - 1 },
            "overdeclared-bound" => binding with { MaxBytes = binding.MaxBytes + 1 },
            "symbolic-link" => binding with { LocalPath = File.CreateSymbolicLink(fixture.Path("apk-index-link"), binding.LocalPath).FullName },
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };
        var inputs = fixture.Inputs with { LocalInputs = fixture.Inputs.LocalInputs.Replace(binding, changed) };
        var failure = await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
            KeycloakSecurity.ResolveRuntimePackagesAsync(fixture.Seed, fixture.Trust, inputs, fixture.Update, fixture.State));
        Assert.Equal(expected, failure.Code);
    }
}
