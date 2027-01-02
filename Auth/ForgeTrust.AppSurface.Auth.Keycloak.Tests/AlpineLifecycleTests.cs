using System.Net;
using System.Text.Json;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

public sealed partial class AlpineResolutionTests
{
    // These fixtures authenticate real test signatures. The scripted transport and Docker adapter
    // cannot prove live HTTPS provenance, native execution, host storage protection or release approval.
    private static RuntimeAcceptance Journal(Candidate fixture, string? head = null, string application = "demo") =>
        head is null
            ? RuntimeAcceptance.FirstUse(fixture.Path("journal"), application, "runtime", fixture.Update.Platform)
            : RuntimeAcceptance.Resume(fixture.Path("journal"), application, "runtime", fixture.Update.Platform, head);

    private static byte[] Acquisition(RuntimeUpdateState state) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        indexUri = state.IndexUri,
        snapshotDigest = state.SnapshotDigest,
        acquiredUtc = state.AcquiredUtc
    });

    private static Task<RuntimePackageCandidate> Preview(Candidate fixture, RuntimeAcceptance acceptance,
        RuntimeUpdateState? state = null)
    {
        var bytes = Acquisition(state ?? fixture.State);
        var receipt = RuntimeAcquisitionReceipt.Read(bytes, KeycloakSecurity.Hash(bytes));
        return KeycloakSecurity.ResolveRuntimePackagesAsync(fixture.Seed, fixture.Trust, fixture.Inputs, fixture.Update,
            acceptance, receipt);
    }

    private static async Task<VerifiedKeycloakImageEvidence> Inspect(Candidate fixture, CapturedKeycloakPlan plan)
    {
        using var final = FinalImage(plan.Resolution!, plan.Platform.Split('/')[1], "", fixture.RuntimeLayers);
        return await KeycloakSecurity.InspectCoreAsync(plan, final.InspectionImage, default, Command(final));
    }

    /// <summary>Retain each signed revision, rebuild an accepted ancestor offline and reject automatic rollback.</summary>
    [Theory]
    [InlineData("amd64")]
    [InlineData("arm64")]
    public async Task ReopenAndRollbackKeepTheProtectedAutomaticFloor(string architecture)
    {
        using var fixture = new Candidate(repository, architecture);
        var first = Journal(fixture);
        using var original = await Preview(fixture, first);
        Assert.Equal(fixture.Seed.SourceImage, original.Recipe.SourceImage);
        using var json = JsonDocument.Parse(original.WritePreview());
        Assert.Equal(new[] { "schemaVersion", "platform", "policyDigest", "snapshotDigest", "outcome", "packages", "failureCode" },
            json.RootElement.EnumerateObject().Select(x => x.Name));
        Assert.Equal(6, json.RootElement.GetProperty("packages").GetArrayLength());
        Assert.False(Directory.Exists(fixture.Path("journal")));
        var old = fixture.Path("old");
        using var initial = await KeycloakSecurity.CaptureAsync(original, fixture.Trust, old);
        var before = await KeycloakSecurity.MaterializeAsync(initial, fixture.Path("before"));
        var image = await Inspect(fixture, initial);
        await Reject(KeycloakFailureCode.ProvenanceRejected, () =>
            KeycloakSecurity.ReopenRollbackAsync(old, new(initial.ResolutionDigest!, initial.ResolutionDigest!), fixture.Trust, first));
        await Reject(KeycloakFailureCode.Conflict, () => KeycloakSecurity.CaptureAsync(original, fixture.Trust, old));
        var firstDigest = await KeycloakSecurity.AcceptRuntimeAsync(old, fixture.Trust, first, image,
            new(initial.ResolutionDigest!, image.Image));
        await Reject(KeycloakFailureCode.Conflict, () => Preview(fixture, first));
        var current = Journal(fixture, firstDigest);
        await Reject(KeycloakFailureCode.Conflict, () =>
            KeycloakSecurity.AcceptRuntimeAsync(old, fixture.Trust, current, image, new(firstDigest, image.Image)));
        await Reject(KeycloakFailureCode.ProvenanceRejected, () =>
            KeycloakSecurity.ReopenRollbackAsync(old, new(firstDigest, firstDigest), fixture.Trust, current));
        var unrelatedWithdrawal = fixture.Trust with { WithdrawnKeys = [new string('f', 64)] };
        using var reopened = await KeycloakSecurity.ReopenRuntimeAsync(old, firstDigest, unrelatedWithdrawal, current);
        Assert.Equal(initial.Digest, reopened.Digest);
        Assert.Equal(before.Digest, (await KeycloakSecurity.MaterializeAsync(reopened, fixture.Path("rechecked"))).Digest);
        Assert.Equal(initial.PolicyDigest, (await Inspect(fixture, reopened)).PolicyDigest);
        fixture.Replace("1.37.0-r35");
        using var next = await Preview(fixture, current);
        using var changes = JsonDocument.Parse(next.WritePreview());
        Assert.Equal(3, changes.RootElement.GetProperty("packages").EnumerateArray().Count(x =>
            x.GetProperty("previousVersion").GetString() == "1.37.0-r34"
            && x.GetProperty("resolvedVersion").GetString() == "1.37.0-r35"));
        var newer = fixture.Path("new");
        using var upgrade = await KeycloakSecurity.CaptureAsync(next, fixture.Trust, newer);
        var inspected = await Inspect(fixture, upgrade);
        await Reject(KeycloakFailureCode.ProvenanceRejected, () =>
            KeycloakSecurity.AcceptRuntimeAsync(newer, fixture.Trust, current, image, new(upgrade.ResolutionDigest!, image.Image)));
        var head = await KeycloakSecurity.AcceptRuntimeAsync(newer, fixture.Trust, current, inspected,
            new(upgrade.ResolutionDigest!, inspected.Image));
        var latest = Journal(fixture, head);
        await Reject(KeycloakFailureCode.Conflict, () => KeycloakSecurity.ReopenRuntimeAsync(old, firstDigest, fixture.Trust, latest));
        await Reject(KeycloakFailureCode.ProvenanceRejected, () =>
            KeycloakSecurity.ReopenRollbackAsync(old, new(firstDigest, firstDigest), fixture.Trust, latest));
        var differentPolicy = fixture.Approve(fixture.Update with { MaxAgeSeconds = 3600 });
        await Reject(KeycloakFailureCode.ProvenanceRejected, () =>
            KeycloakSecurity.ReopenRollbackAsync(old, new(head, firstDigest), differentPolicy, latest));
        fixture.Replace("1.37.0-r34");
        await Reject(KeycloakFailureCode.Conflict, () => Preview(fixture, latest));
        foreach (var binding in fixture.Inputs.LocalInputs)
            File.Delete(binding.LocalPath);
        using var rollback = await KeycloakSecurity.ReopenRollbackAsync(old, new(head, firstDigest), fixture.Trust, latest);
        Assert.Equal(before.Digest, (await KeycloakSecurity.MaterializeAsync(rollback, fixture.Path("after"))).Digest);
        Assert.Equal(initial.Digest, rollback.Digest);
        Assert.Equal("1.37.0-r35", latest.Read(fixture.Seed, default)["busybox"]);
        await Reject(KeycloakFailureCode.Conflict, () =>
            KeycloakSecurity.AcceptRuntimeAsync(old, fixture.Trust, latest, image, new(firstDigest, image.Image)));
    }

    /// <summary>Malformed scope settings fail before filesystem access and never disclose host paths.</summary>
    [Theory]
    [InlineData("", "demo", "runtime", "linux/amd64")]
    [InlineData("protected", " ", "runtime", "linux/amd64")]
    [InlineData("protected", "demo", "", "linux/amd64")]
    [InlineData("protected", "demo", "runtime", "linux/other")]
    public void HostDecisionsRejectInvalidScopes(string root, string application, string profile, string platform)
    {
        var first = Assert.Throws<KeycloakSecurityException>(() =>
            RuntimeAcceptance.FirstUse(root, application, profile, platform));
        var resume = Assert.Throws<KeycloakSecurityException>(() =>
            RuntimeAcceptance.Resume(root, application, profile, platform, new string('a', 64)));
        Assert.Equal(KeycloakFailureCode.Invalid, first.Code);
        Assert.Equal(first.Code, resume.Code);
        Assert.Null(first.InnerException);
        Assert.Null(resume.InnerException);
    }

    /// <summary>Missing trusted host inputs must reject before any HTTP request or mutable acceptance effect.</summary>
    [Fact]
    public async Task HostDecisionsCannotBeInferredFromLocalArtifacts()
    {
        using var fixture = new Candidate(repository);
        var first = Journal(fixture);
        Assert.Equal(KeycloakFailureCode.Conflict, Assert.Throws<KeycloakSecurityException>(() =>
            Journal(fixture, "invalid")).Code);
        await Reject(KeycloakFailureCode.ProvenanceRejected, () => KeycloakSecurity.ResolveRuntimePackagesAsync(
            fixture.Seed, fixture.Trust, fixture.Inputs, fixture.Update, first, null!));
        var bytes = Acquisition(fixture.State);
        var receipt = RuntimeAcquisitionReceipt.Read(bytes, KeycloakSecurity.Hash(bytes));
        await Reject(KeycloakFailureCode.ProvenanceRejected, () => KeycloakSecurity.ResolveRuntimePackagesAsync(
            fixture.Seed, fixture.Trust, fixture.Inputs, fixture.Update, null!, receipt));
        await Reject(KeycloakFailureCode.ProvenanceRejected, () => KeycloakSecurity.AcquireRuntimePackagesAsync(
            fixture.Seed, fixture.Trust, fixture.Inputs, fixture.Update, null!));
        await Reject(KeycloakFailureCode.ProvenanceRejected, () => KeycloakSecurity.ReopenRuntimeAsync(
            fixture.Path("absent"), fixture.State.SnapshotDigest, fixture.Trust, null!));
        await Reject(KeycloakFailureCode.ProvenanceRejected, () =>
            KeycloakSecurity.ReopenRollbackAsync(fixture.Path("absent"), null!, fixture.Trust, first));
        await Reject(KeycloakFailureCode.ProvenanceRejected, () =>
            KeycloakSecurity.ReopenRollbackAsync(fixture.Path("absent"), new("", ""), fixture.Trust, first));
        await Reject(KeycloakFailureCode.Cancelled, () => KeycloakSecurity.AcquireRuntimePackagesAsync(
            fixture.Seed, fixture.Trust, fixture.Inputs, fixture.Update, first, new(true)));
        await Reject(KeycloakFailureCode.DigestMismatch, () => KeycloakSecurity.AcquireRuntimePackagesAsync(
            fixture.Seed, fixture.Trust, fixture.Inputs, fixture.Update, first));
        Assert.False(Directory.Exists(fixture.Path("journal")));
    }

    /// <summary>Reject wrong scope, revocation, damaged objects and forged heads before returning any usable plan.</summary>
    [Theory]
    [InlineData("withdrawn", KeycloakFailureCode.ProvenanceRejected)]
    [InlineData("scope", KeycloakFailureCode.Conflict)]
    [InlineData("missing", KeycloakFailureCode.MaterialUnavailable)]
    [InlineData("object", KeycloakFailureCode.DigestMismatch)]
    [InlineData("manifest", KeycloakFailureCode.DigestMismatch)]
    [InlineData("receipt", KeycloakFailureCode.DigestMismatch)]
    [InlineData("pin", KeycloakFailureCode.DigestMismatch)]
    [InlineData("cancel", KeycloakFailureCode.Cancelled)]
    public async Task PendingReplayRequiresAuthorityAndEveryRetainedByte(string mutation, KeycloakFailureCode code)
    {
        using var fixture = new Candidate(repository);
        var first = Journal(fixture);
        using var candidate = await Preview(fixture, first);
        var directory = fixture.Path("pending");
        using var captured = await KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, directory);
        var digest = captured.ResolutionDigest!;
        var policy = fixture.Trust;
        var file = TestPathUtils.PathUnder(directory, "objects", fixture.State.SnapshotDigest);
        switch (mutation)
        {
            case "withdrawn": policy = policy with { WithdrawnKeys = [fixture.Update.SigningFingerprint] }; break;
            case "scope": first = Journal(fixture, application: "other"); break;
            case "missing": File.Delete(file); break;
            case "object": ReplaceFile(file); break;
            case "manifest": ReplaceFile(TestPathUtils.PathUnder(directory, "objects", "snapshot.json")); break;
            case "receipt": File.AppendAllText(TestPathUtils.PathUnder(directory, "resolution.json"), "!"); break;
            case "pin": digest = new string('f', 64); break;
        }
        await Reject(code, () => KeycloakSecurity.ReopenRuntimeAsync(directory, digest, policy, first, new(mutation == "cancel")));
        Assert.False(Directory.Exists(fixture.Path("journal")));
    }

    private static void ReplaceFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        bytes[0] ^= 1;
        File.Delete(path);
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>Even competing identical approvals get one commit. Stale candidates cannot be captured again.</summary>
    [Fact]
    public async Task AcceptanceIsExclusiveAndRequiresTheExactIndependentDecision()
    {
        using var fixture = new Candidate(repository);
        var first = Journal(fixture);
        using var candidate = await Preview(fixture, first);
        var directory = fixture.Path("captured");
        using var captured = await KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, directory);
        var evidence = await Inspect(fixture, captured);
        var approval = new RuntimeImageApproval(captured.ResolutionDigest!, evidence.Image);
        Task<string> Accept(RuntimeImageApproval decision, CancellationToken token = default) =>
            KeycloakSecurity.AcceptRuntimeAsync(directory, fixture.Trust, first, evidence, decision, token);
        await Reject(KeycloakFailureCode.ProvenanceRejected, () => Accept(null!));
        foreach (var wrong in new[]
        {
            evidence.Image with { ManifestDigest = evidence.Image.ConfigDigest },
            evidence.Image with { ConfigDigest = evidence.Image.ManifestDigest },
            evidence.Image with { Platform = "linux/arm64" },
            evidence.Image with { DiffIds = default },
            evidence.Image with { DiffIds = [] }
        })
            await Reject(KeycloakFailureCode.ProvenanceRejected, () => Accept(approval with { Image = wrong }));
        await Reject(KeycloakFailureCode.Cancelled, () => Accept(approval, new(true)));
        await Reject(KeycloakFailureCode.Conflict, () =>
            Preview(fixture, Journal(fixture, approval.ResolutionDigest)));
        Assert.False(Directory.Exists(fixture.Path("journal")));
        var attempts = new[] { Accept(approval), Accept(approval) };
        var conflict = await Assert.ThrowsAsync<KeycloakSecurityException>(() => Task.WhenAll(attempts));
        Assert.Equal(KeycloakFailureCode.Conflict, conflict.Code);
        Assert.Equal(approval.ResolutionDigest, await Assert.Single(attempts, task => task.IsCompletedSuccessfully));
        await Reject(KeycloakFailureCode.Conflict, () => KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, fixture.Path("stale")));
        Assert.False(Directory.Exists(fixture.Path("stale")));
    }

    /// <summary>A damaged or missing journal must never become an empty history or supply automatic floors.</summary>
    [Fact]
    public async Task ProtectedJournalRejectsCorruptionAndLoss()
    {
        using var fixture = new Candidate(repository);
        var first = Journal(fixture);
        using var candidate = await Preview(fixture, first);
        var directory = fixture.Path("captured");
        using var captured = await KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, directory);
        var evidence = await Inspect(fixture, captured);
        var head = await KeycloakSecurity.AcceptRuntimeAsync(directory, fixture.Trust, first, evidence,
            new(captured.ResolutionDigest!, evidence.Image));
        var current = Journal(fixture, head);
        var slot = Assert.Single(Directory.EnumerateFiles(fixture.Path("journal"), "*.json", SearchOption.AllDirectories));
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(slot))!;
        using (var stream = File.OpenWrite(slot))
            stream.SetLength(RuntimeAcceptance.ReceiptLimit + 1);
        await Reject(KeycloakFailureCode.Conflict, () => Preview(fixture, current));
        foreach (var broken in new[] { "", "{}", "!" })
        {
            File.WriteAllText(slot, broken);
            await Reject(KeycloakFailureCode.Conflict, () => Preview(fixture, current));
        }
        foreach (var field in new[] { "scope", "platform", "previousReceiptDigest", "previousVersion", "resolvedVersion", "name" })
        {
            var altered = json.DeepClone();
            var target = field is "previousVersion" or "resolvedVersion" or "name" ? altered["packages"]![0]! : altered;
            target[field] = "invalid";
            File.WriteAllText(slot, altered.ToJsonString());
            await Reject(KeycloakFailureCode.Conflict, () => Preview(fixture, current));
        }
        json["packages"]![0]!["name"] = null;
        File.WriteAllText(slot, json.ToJsonString());
        await Reject(KeycloakFailureCode.Conflict, () => Preview(fixture, current));
        File.Delete(slot);
        await Reject(KeycloakFailureCode.Conflict, () => Preview(fixture, current));
    }

    /// <summary>Host receipt authentication is separate from signed index validation. Rereading cannot refresh old inputs.</summary>
    [Fact]
    public async Task ReceiptMustBePinnedClosedOriginalAndFresh()
    {
        using var fixture = new Candidate(repository);
        var first = Journal(fixture);
        var bytes = Acquisition(fixture.State);
        Assert.Equal(KeycloakFailureCode.ProvenanceRejected, Assert.Throws<KeycloakSecurityException>(() =>
            RuntimeAcquisitionReceipt.Read(bytes, new string('a', 64))).Code);
        foreach (var malformed in new byte[][] { "null"u8.ToArray(), "{}"u8.ToArray(), new byte[16385] })
            Assert.Equal(KeycloakFailureCode.ProvenanceRejected, Assert.Throws<KeycloakSecurityException>(() =>
                RuntimeAcquisitionReceipt.Read(malformed, KeycloakSecurity.Hash(malformed))).Code);
        await Reject(KeycloakFailureCode.ProvenanceRejected, () =>
            Preview(fixture, first, fixture.State with { AcquiredUtc = DateTimeOffset.UtcNow.AddDays(-2) }));
        await Reject(KeycloakFailureCode.Conflict, () =>
            Preview(fixture, RuntimeAcceptance.FirstUse(fixture.Path("journal"), "demo", "other", fixture.Update.Platform)));
        await Reject(KeycloakFailureCode.Conflict, () =>
            Preview(fixture, RuntimeAcceptance.FirstUse(fixture.Path("journal"), "demo", "runtime", "linux/arm64")));
        using var candidate = await Preview(fixture, first);
        File.Delete(fixture.Path("apk-busybox"));
        await Reject(KeycloakFailureCode.MaterialUnavailable, () =>
            KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, fixture.Path("missing")));
        Assert.False(Directory.Exists(fixture.Path("missing")));
    }

    /// <summary>Request only the signed highest compatible members. Reject origin denial before any request.</summary>
    [Fact]
    public async Task AuthenticatedAcquisitionDerivesAllSixUrlsAndRechecksTheSelectedBytes()
    {
        using var fixture = new Candidate(repository);
        fixture.Replace("1.37.0-r35");
        var first = Journal(fixture);
        var fixedInputs = fixture.Inputs with
        {
            LocalInputs = [.. fixture.Inputs.LocalInputs.Where(x => !x.MaterialId.StartsWith("apk-", StringComparison.Ordinal))]
        };
        var handler = new Repository(fixture);
        using var download = new AlpineDownload(handler);
        Task<RuntimePackageCandidate> Acquire(KeycloakMaterialTrustPolicy trust) =>
            KeycloakSecurity.AcquireRuntimeCoreAsync(fixture.Seed, trust, fixedInputs, fixture.Update, first, download, default);
        await Reject(KeycloakFailureCode.ProvenanceRejected, () => Acquire(fixture.Trust with { PermittedHttpsOrigins = ["https://other.example/"] }));
        Assert.Empty(handler.Uris);
        await Reject(KeycloakFailureCode.ProvenanceRejected, () =>
            Acquire(fixture.Trust with { PermittedPathMappings = [fixture.State.IndexUri] }));
        Assert.Equal(fixture.State.IndexUri, Assert.Single(handler.Uris));
        handler.Uris.Clear();
        using var candidate = await Acquire(fixture.Trust);
        Assert.Equal(7, handler.Uris.Count);
        Assert.Equal(fixture.State.IndexUri, handler.Uris[0]);
        Assert.Equal(3, handler.Uris.Count(x => x.EndsWith("-1.37.0-r35.apk", StringComparison.Ordinal)));
        using var plan = await KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, fixture.Path("acquired"));
        Assert.NotNull(plan.ResolutionDigest);
        File.AppendAllText(fixture.Path("apk-zlib"), "!");
        await Reject(KeycloakFailureCode.DigestMismatch, () => Acquire(fixture.Trust));
    }

    /// <summary>Reopen must derive the module allowance from the same independently authorized synthetic base.</summary>
    [Theory]
    [InlineData("arm64", Arm64ModuleBytes)]
    [InlineData("amd64", Amd64ModuleBytes)]
    public async Task ReopenRevalidatesCorrettoBeforeGrantingTheModuleException(string architecture, long currentSize)
    {
        using var fixture = new Candidate(repository, architecture, ModuleLayer(currentSize + 5));
        var first = Journal(fixture);
        using var candidate = await Preview(fixture, first);
        var directory = fixture.Path("corretto");
        using var plan = await KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, directory);
        var denied = fixture.Trust with
        {
            MaterialSha256ByIdentity = fixture.Trust.MaterialSha256ByIdentity.Remove("runtime-oci")
        };
        await Reject(KeycloakFailureCode.ProvenanceRejected, () =>
            KeycloakSecurity.ReopenRuntimeAsync(directory, plan.ResolutionDigest!, denied, first));
        using var reopened = await KeycloakSecurity.ReopenRuntimeAsync(directory, plan.ResolutionDigest!, fixture.Trust, first);
        Assert.Equal(currentSize + 5, reopened.Corretto!.Modules.Length);
        Assert.Equal(plan.Corretto!.Modules.Sha256, reopened.Corretto.Modules.Sha256);
    }

    /// <summary>A rolling material ID cannot double as a separately approved image, launcher or template.</summary>
    [Theory]
    [InlineData("archive")]
    [InlineData("index")]
    [InlineData("frontend")]
    [InlineData("launcher")]
    [InlineData("template")]
    public async Task RollingIdCannotAuthorizeFixedInputs(string role)
    {
        using var fixture = new Candidate(repository);
        const string id = "apk-zlib";
        var original = fixture.Seed;
        var hash = original.MaterialReferences.Single(x => x.Id == id).Sha256;
        var seed = role switch
        {
            "archive" => original with { SourceImage = original.SourceImage with { ArchiveMaterialId = id } },
            "index" => original with { SourceImage = original.SourceImage with { IndexMaterialId = id } },
            "frontend" => original with
            {
                RuntimeFrontendOciIdentities = [original.RuntimeFrontendOciIdentities.Single() with { ArchiveMaterialId = id }]
            },
            "launcher" => original with
            {
                ThemeInputs = [new("launcher", hash, null, id) { LocalInputId = id, DestinationPath = "/opt/keycloak/bin/launcher" }]
            },
            "template" => original with { TemplateBaseline = new("/opt/keycloak/lib/themes.jar", hash, "login.ftl", hash, id) },
            _ => throw new ArgumentException(nameof(role))
        };
        var update = fixture.Update with { SeedRecipeSha256 = KeycloakSecurity.Hash(KeycloakCanonicalJson.Write(seed)) };
        await Reject(KeycloakFailureCode.ProvenanceRejected, () =>
            KeycloakSecurity.ResolveRuntimePackagesAsync(seed, fixture.Approve(update), fixture.Inputs, update, fixture.State));
    }

    /// <summary>Reject an unreadable successor before an append. Synthetic lengths avoid allocating a GiB.</summary>
    [Fact]
    public void AcceptanceReservesCapacityForTheNewReceipt()
    {
        RuntimeAcceptance.RequireCapacity(65_535, 1L << 30);
        Assert.Equal(KeycloakFailureCode.Conflict, Assert.Throws<KeycloakSecurityException>(() =>
            RuntimeAcceptance.RequireCapacity(65_536, 1)).Code);
        Assert.Equal(KeycloakFailureCode.Conflict, Assert.Throws<KeycloakSecurityException>(() =>
            RuntimeAcceptance.RequireCapacity(1, (1L << 30) + 1)).Code);
    }

    private sealed class Repository(Candidate fixture) : HttpMessageHandler
    {
        internal List<string> Uris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.OriginalString;
            Uris.Add(uri);
            var file = uri[fixture.Update.Repository.Length..];
            var id = file == "APKINDEX.tar.gz" ? "apk-index" : "apk-" + RuntimeUpdatePolicy.Names.Single(name =>
                file.StartsWith(name + "-", StringComparison.Ordinal) && char.IsAsciiDigit(file[name.Length + 1]));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { RequestMessage = request, Content = new ByteArrayContent(File.ReadAllBytes(fixture.Path(id))) });
        }
    }

    private static async Task Reject(KeycloakFailureCode code, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<KeycloakSecurityException>(action);
        Assert.Equal(code, error.Code);
        Assert.Null(error.InnerException);
    }
}
