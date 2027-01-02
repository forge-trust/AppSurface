using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak.Tests.Tests;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

/// <summary>
/// Exercise real signatures, captured OCI graphs and offline contexts with ephemeral keys and synthetic packages.
/// The scripted Docker transport cannot qualify a host, executable APKs, a server launch or release acceptance.
/// </summary>
public sealed partial class AlpineResolutionTests(AlpineFixture repository, AlpineResolutionTests.InspectionBaseline inspection)
    : IClassFixture<AlpineFixture>, IClassFixture<AlpineResolutionTests.InspectionBaseline>
{
    /// <summary>Repeated candidates share the signed content without sharing any writable buffers.</summary>
    [Fact]
    public void BaselineCopiesIsolatePackageBytesAndKeepArchitecturesDistinct()
    {
        var first = repository.CopyBaseline("x86_64");
        var second = repository.CopyBaseline("x86_64");
        Assert.NotSame(repository.Key, repository.Key);
        Assert.NotSame(first.Index, second.Index);
        Assert.Equal(first.Index, second.Index);
        Assert.NotSame(first.Records, second.Records);
        Assert.Equal(first.Records, second.Records);
        Assert.NotSame(first.Packages, second.Packages);
        foreach (var (name, bytes) in first.Packages)
        {
            Assert.NotSame(bytes, second.Packages[name]);
            Assert.Equal(bytes, second.Packages[name]);
        }
        Assert.NotEqual(first.Records, repository.CopyBaseline("aarch64").Records);
    }

    /// <summary>All BusyBox siblings must roll without new owner approval. The old capture must survive removal of its sources.</summary>
    [Theory]
    [InlineData("amd64")]
    [InlineData("arm64")]
    public async Task SignedReplacementRetainsOriginalOfflineContextAndBindsImageEvidence(string architecture)
    {
        using var fixture = new Candidate(repository, architecture);
        var original = await fixture.Resolve();
        Assert.Equal(original.Write(), (await fixture.Resolve()).Write());
        using var plan = await KeycloakSecurity.CaptureAsync(original, fixture.Trust, fixture.Path("snapshot"));
        var before = await KeycloakSecurity.MaterializeAsync(plan, fixture.Path("before"));
        var history = fixture.AcceptedState(original, plan);
        fixture.Replace("1.37.0-r35");
        var next = await fixture.Resolve(state: history with { SnapshotDigest = fixture.State.SnapshotDigest });
        Assert.NotEqual(original.Recipe, next.Recipe);
        Assert.Equal(3, next.Inventory.Count(x => x.Version == "1.37.0-r35"));
        Assert.Equal(original.Update, next.Update);
        Assert.DoesNotContain(fixture.Image.Root, Encoding.UTF8.GetString(next.Write()));
        using var second = await KeycloakSecurity.CaptureAsync(next, fixture.Trust, fixture.Path("snapshot2"));
        Assert.NotEqual(plan.Digest, second.Digest);
        foreach (var binding in fixture.Inputs.LocalInputs)
            File.Delete(binding.LocalPath);
        var after = await KeycloakSecurity.MaterializeAsync(plan, fixture.Path("after"));
        Assert.Equal(before.Digest, after.Digest);
        Assert.Contains("--network=none", after.CreateDockerBuildArguments("local:alpine-fixture"));
        var dockerfile = File.ReadAllText(TestPathUtils.PathUnder(after.DirectoryPath, "Dockerfile"));
        Assert.Contains("apk --no-network --no-cache --repositories-file /dev/null add", dockerfile);
        Assert.Contains("USER 1000:0", dockerfile);
        Assert.DoesNotContain("https:", dockerfile);
        Assert.DoesNotContain("dpkg", dockerfile);
        foreach (var package in original.Recipe.Operations.OfType<KeycloakOperation.RuntimeProfileOperation>().Single().Profile.RequiredPackages)
            Assert.Equal(package.Sha256, KeycloakSecurity.Hash(File.ReadAllBytes(
                TestPathUtils.PathUnder(after.DirectoryPath, "apks", package.Name + ".apk"))));

        using var final = FinalImage(original, architecture, "", fixture.RuntimeLayers);
        var evidence = await KeycloakSecurity.InspectCoreAsync(plan, final.InspectionImage, default, Command(final));
        Assert.Equal(plan.Digest, evidence.PlanDigest);
        Assert.Equal(6, evidence.Checks.Count(x => x.Id.StartsWith("payload:", StringComparison.Ordinal)));
        Assert.Contains(evidence.Checks, x => x.Id == "runtime:installed-inventory");
    }

    /// <summary>Reject changed installed identities, file bytes or account even when the export is internally consistent.</summary>
    [Theory]
    [InlineData("payload")]
    [InlineData("account")]
    [InlineData("missing-account")]
    [InlineData("duplicate-package")]
    [InlineData("checksum")]
    [InlineData("inventory")]
    [InlineData("unchanged-size")]
    [InlineData("unchanged-field")]
    [InlineData("managed-path")]
    [InlineData("managed-mode")]
    [InlineData("managed-checksum")]
    [InlineData("managed-extra")]
    [InlineData("world")]
    [InlineData("group")]
    [InlineData("backup")]
    [InlineData("shadow")]
    [InlineData("triggers")]
    [InlineData("log")]
    [InlineData("log-time")]
    [InlineData("log-command")]
    [InlineData("log-upgrade")]
    [InlineData("log-prefix")]
    [InlineData("log-size")]
    [InlineData("metadata-link")]
    [InlineData("managed-size")]
    [InlineData("duplicate-file")]
    [InlineData("stale-zlib")]
    [InlineData("launcher")]
    [InlineData("extra")]
    [InlineData("deleted")]
    [InlineData("alias")]
    [InlineData("hardlink")]
    [InlineData("linked-parent")]
    [InlineData("type")]
    [InlineData("mode")]
    [InlineData("uid")]
    [InlineData("gid")]
    [InlineData("metadata-mode")]
    [InlineData("prefix")]
    public Task InspectionRejectsDrift(string mutation) => inspection.AssertRejectedAsync(repository, mutation);

    /// <summary>Owns the read-only amd64 plan used by the final-image drift cases in this test class.</summary>
    /// <remarks>Only these sequential theory rows use this plan. Cases that change the base image,
    /// replace packages or edit captured inputs must construct a private candidate.</remarks>
    public sealed class InspectionBaseline : IDisposable
    {
        private Candidate? _fixture;
        private CapturedKeycloakPlan? _plan;
        private Task<(RuntimePackageResolution Candidate, CapturedKeycloakPlan Plan)>? _verified;

        /// <summary>Verifies the unmodified image once, then inspects a separate image for each mutation.</summary>
        internal async Task AssertRejectedAsync(AlpineFixture signer, string mutation)
        {
            var fixture = _fixture ??= new Candidate(signer);
            var (candidate, plan) = await (_verified ??= VerifyBaselineAsync(fixture));
            using var image = FinalImage(candidate, "amd64", mutation, fixture.RuntimeLayers);
            await AssertRejectedBeforeProbe(plan, image);
        }

        private async Task<(RuntimePackageResolution, CapturedKeycloakPlan)> VerifyBaselineAsync(Candidate fixture)
        {
            var candidate = await fixture.Resolve();
            _plan = await KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, fixture.Path("snapshot"));
            using var healthy = FinalImage(candidate, "amd64", "", fixture.RuntimeLayers);
            var evidence = await KeycloakSecurity.InspectCoreAsync(_plan, healthy.InspectionImage, default, Command(healthy));
            Assert.Equal(_plan.Digest, evidence.PlanDigest);
            return (candidate, _plan);
        }

        /// <summary>Closes the captured plan before removing its private snapshot and base image.</summary>
        public void Dispose()
        {
            _plan?.Dispose();
            _fixture?.Dispose();
        }
    }

    /// <summary>An unchanged package count cannot conceal replacement of a required package name.</summary>
    [Fact]
    public async Task InspectionRejectsRenamedPackageBeforeReadingPayloads()
    {
        using var fixture = new Candidate(repository);
        var candidate = await fixture.Resolve();
        using var image = FinalImage(candidate, "amd64", "", fixture.RuntimeLayers, files =>
            ReplaceText(files, RuntimeUpdatePolicy.Installed, "P:busybox\n", "P:other\n"));
        var (baseline, observed) = ReadInspectionPair(fixture, image);
        var failure = Assert.Throws<InvalidDataException>(() =>
            KeycloakSecurity.InspectAlpine(candidate, baseline, observed, fixture.Image.Root, [], default));
        Assert.Equal("Installed Alpine package differs from verified inventory.", failure.Message);
    }

    private static async Task AssertRejectedBeforeProbe(CapturedKeycloakPlan plan, TinyImageFixture image)
    {
        var command = Command(image);
        var probed = false;
        var failure = await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
            KeycloakSecurity.InspectCoreAsync(plan, image.InspectionImage, default, (args, token) =>
            {
                probed |= args[0] is "create" or "start";
                return command(args, token);
            }));
        Assert.Equal(KeycloakFailureCode.InspectionFailed, failure.Code);
        Assert.False(probed);
    }

    /// <summary>Reject repacked or mismatched fixed OCI bytes before preview, even when the manifest pins are unchanged.</summary>
    [Fact]
    public async Task PreviewChecksArchiveBytesAndCurrentWithdrawalBeforeCapture()
    {
        using var fixture = new Candidate(repository);
        var candidate = await fixture.Resolve();
        var withdrawn = fixture.Trust with { WithdrawnKeys = [fixture.Update.SigningFingerprint] };
        var failure = await Assert.ThrowsAsync<KeycloakSecurityException>(async () =>
            await KeycloakSecurity.CaptureAsync(candidate, withdrawn, fixture.Path("withdrawn")));
        Assert.Equal(KeycloakFailureCode.ProvenanceRejected, failure.Code);
        Assert.False(Directory.Exists(fixture.Path("withdrawn")));
        var path = fixture.Path("frontend-bytes");
        var archive = File.ReadAllBytes(path);
        archive[0] ^= 1;
        File.WriteAllBytes(path, archive);
        var mismatch = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve());
        Assert.Equal(KeycloakFailureCode.DigestMismatch, mismatch.Code);
    }

    /// <summary>The signed binsh control can be portable, but the selected index entry must name the target.</summary>
    [Theory]
    [InlineData("amd64", "x86_64")]
    [InlineData("arm64", "aarch64")]
    public async Task PreviewRejectsNoarchIndexBeforeOpeningAnyApk(string architecture, string target)
    {
        using var fixture = new Candidate(repository, architecture);
        var candidate = await fixture.Resolve();
        var runtime = candidate.Recipe.Operations.OfType<KeycloakOperation.RuntimeProfileOperation>().Single().Profile;
        Assert.Equal(target, runtime.RequiredPackages.Single(p => p.Name == "busybox-binsh").Architecture);
        Assert.Equal("noarch", candidate.Inventory.Single(p => p.Name == "busybox-binsh").Architecture);
        KeycloakRecipeValidation.Validate(candidate.Recipe);

        fixture.Replace("1.37.0-r34", noarchBinshIndex: true);
        File.Delete(fixture.Path("apk-busybox"));
        var error = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve());
        Assert.Equal(KeycloakFailureCode.Unsupported, error.Code);
    }

    /// <summary>Retain portable binsh through signed preview, capture and inspection when only zlib changes.</summary>
    [Theory]
    [InlineData("amd64", "x86_64")]
    [InlineData("arm64", "aarch64")]
    public async Task ZlibOnlyUpgradeRetainsPortableBinsh(string architecture, string target)
    {
        using var fixture = new Candidate(repository, architecture, retainedBinshControl: "noarch");
        var candidate = await fixture.Resolve();
        var profile = candidate.Recipe.Operations.OfType<KeycloakOperation.RuntimeProfileOperation>().Single().Profile;
        Assert.Equal(target, profile.RequiredPackages.Single(p => p.Name == "busybox-binsh").Architecture);
        Assert.Equal("noarch", candidate.Inventory.Single(p => p.Name == "busybox-binsh").Architecture);
        Assert.Equal("1.4-r0", candidate.Inventory.Single(p => p.Name == "zlib").Version);

        using var plan = await KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, fixture.Path("snapshot"));
        using var final = FinalImage(candidate, architecture, "", fixture.RuntimeLayers, files =>
            files["var/log/apk.log"] = Encoding.UTF8.GetBytes(InstallHeader(target).Insert(0, "initial\n")
                .Append("(1/1) Upgrading zlib (1.3.2-r1 -> 1.4-r0)\nOK: 1.0 MiB in 7 packages\n").ToString()));
        var evidence = await KeycloakSecurity.InspectCoreAsync(plan, final.InspectionImage, default, Command(final));
        Assert.Contains(evidence.Checks, x => x.Id == "package:busybox-binsh:noarch");
    }

    /// <summary>A matching Q1 and target-specific index cannot turn a native control into a portable installed record.</summary>
    [Theory]
    [InlineData("amd64", "x86_64")]
    [InlineData("arm64", "aarch64")]
    public async Task RetainedPortableBinshRequiresPortableSignedControl(string architecture, string target)
    {
        using var fixture = new Candidate(repository, architecture, retainedBinshControl: target);
        var error = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve());
        Assert.Equal(KeycloakFailureCode.Conflict, error.Code);
        Assert.Equal(KeycloakSafePhase.Acquisition, error.Phase);
        Assert.Equal(KeycloakEffectState.None, error.Effect);
    }

    /// <summary>Default and empty immutable arrays must both produce a typed Alpine validation error.</summary>
    [Fact]
    public void AlpineComponentsRequireInitializedMain()
    {
        using var fixture = new Candidate(repository);
        var seed = fixture.Seed;
        KeycloakRecipeValidation.Validate(seed);
        var profile = seed.Operations.OfType<KeycloakOperation.RuntimeProfileOperation>().Single().Profile;
        var snapshot = profile.RepositorySnapshots.Single();
        foreach (var components in new ImmutableArray<string>[] { default, [], ["main", "main"] })
        {
            var invalid = profile with { RepositorySnapshots = [snapshot with { Components = components }] };
            var recipe = seed with { Operations = [new KeycloakOperation.RuntimeProfileOperation(invalid)] };
            Assert.Equal(KeycloakFailureCode.Invalid,
                Assert.Throws<KeycloakSecurityException>(() => KeycloakRecipeValidation.Validate(recipe)).Code);
        }
    }

    /// <summary>Reject the Jackson operation whose embedded CLI source is fixed to the prior Keycloak release.</summary>
    [Fact]
    public void AlpineRequiresMatchingSourceAndClosedPackageSet()
    {
        using var fixture = new Candidate(repository);
        var seed = fixture.Seed;
        var runtime = Assert.IsType<KeycloakOperation.RuntimeProfileOperation>(Assert.Single(seed.Operations)).Profile;
        var archive = seed with { Operations = [.. seed.Operations, TestRecipes.Archive()] };
        Assert.Equal(KeycloakFailureCode.Unsupported,
            Assert.Throws<KeycloakSecurityException>(() => KeycloakRecipeValidation.Validate(archive)).Code);
        var snapshot = runtime.RepositorySnapshots.Single();
        RuntimeProfile[] invalid =
        [
            runtime with { TemplateName = "temurin-ubuntu" },
            runtime with { RemovedPackages = [new("curl", "x86_64", "1-r0")] },
            runtime with { RequiredPackages = runtime.RequiredPackages.RemoveAt(0) },
            runtime with { RuntimeOciIdentities = [runtime.RuntimeOciIdentities.Single() with { Platform = "linux/arm64" }] },
            runtime with { RepositorySnapshots = [snapshot with { Suite = "edge" }] },
            runtime with { RepositorySnapshots = [snapshot with { Components = ["community"] }] },
            runtime with { RepositorySnapshots = [snapshot with { Architectures = ["aarch64"] }] },
            runtime with { RepositorySnapshots = [snapshot with { KeyringMaterialId = "mirror" }] },
            runtime with { RequiredPackages = [.. runtime.RequiredPackages.Select(p => p with { Architecture = "aarch64" })] }
        ];
        foreach (var profile in invalid)
            Assert.Throws<KeycloakSecurityException>(() => KeycloakRecipeValidation.Validate(seed with
            {
                Operations = [new KeycloakOperation.RuntimeProfileOperation(profile)]
            }));
    }

    /// <summary>A matching seed digest cannot authorize an Alpine update for the legacy theme-only profile.</summary>
    [Fact]
    public async Task AlpinePreviewRejectsLegacySeed()
    {
        using var fixture = new Candidate(repository);
        var image = fixture.Image;
        var update = fixture.Update with { SeedRecipeSha256 = image.Bindings.ReviewedRecipeId };
        var failure = await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
            KeycloakSecurity.ResolveRuntimePackagesAsync(image.Recipe, fixture.Approve(update), image.Bindings, update, fixture.State));
        Assert.Equal(KeycloakFailureCode.ProvenanceRejected, failure.Code);
        Assert.Equal(KeycloakSafePhase.Acquisition, failure.Phase);
    }

    /// <summary>Reject remote materials and attempts to bind a local file to a protected trust identity.</summary>
    [Theory]
    [InlineData("runtime-resolution")]
    [InlineData("runtime-update-policy")]
    [InlineData("remote")]
    public async Task AlpinePreviewRequiresLocalMaterialOutsideReservedIdentities(string id)
    {
        using var fixture = new Candidate(repository);
        var local = id != "remote";
        var material = new KeycloakMaterialReference(id, local ? "" : fixture.Update.Repository + "extra",
            fixture.State.SnapshotDigest, 1048576)
        { CapturedHostInput = local };
        var seed = fixture.Seed with
        {
            MaterialReferences = fixture.Seed.MaterialReferences.Add(material),
            CapturedHostInputs = local ? fixture.Seed.CapturedHostInputs.Add(id) : fixture.Seed.CapturedHostInputs
        };
        var update = fixture.Update with { SeedRecipeSha256 = KeycloakSecurity.Hash(KeycloakCanonicalJson.Write(seed)) };
        var trust = fixture.Approve(update);
        if (!trust.MaterialSha256ByIdentity.ContainsKey(id))
            trust = trust with { MaterialSha256ByIdentity = trust.MaterialSha256ByIdentity.Add(id, material.Sha256) };
        var inputs = fixture.Inputs with { ReviewedRecipeId = update.SeedRecipeSha256 };
        var failure = await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
            KeycloakSecurity.ResolveRuntimePackagesAsync(seed, trust, inputs, update, fixture.State));
        Assert.Equal(KeycloakFailureCode.ProvenanceRejected, failure.Code);
        Assert.Contains("Require local material", failure.NextAction, StringComparison.Ordinal);
    }

    /// <summary>Current host withdrawal must stop both preview and capture with a trust diagnostic and no staged plan.</summary>
    [Theory]
    [InlineData("origin")]
    [InlineData("path")]
    [InlineData("fixed")]
    public async Task CurrentHostDenialIsAlwaysAProvenanceFailure(string field)
    {
        using var fixture = new Candidate(repository);
        var candidate = await fixture.Resolve();
        var trust = field switch
        {
            "origin" => fixture.Trust with { PermittedHttpsOrigins = ["https://other.example/"] },
            "path" => fixture.Trust with { PermittedPathMappings = ["https://fixtures.example/other/"] },
            _ => fixture.Trust with { MaterialSha256ByIdentity = fixture.Trust.MaterialSha256ByIdentity.Remove("index") }
        };
        var preview = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve(trust: trust));
        var destination = fixture.Path("denied");
        var capture = await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
            KeycloakSecurity.CaptureAsync(candidate, trust, destination));
        Assert.Equal(KeycloakFailureCode.ProvenanceRejected, preview.Code);
        Assert.Equal(preview.Code, capture.Code);
        Assert.False(Directory.Exists(destination));
    }

    /// <summary>Reject self-approval, stale receipts, absent history and withdrawn authority before accepting any derived digest.</summary>
    [Theory]
    [InlineData("withdrawn")]
    [InlineData("unapproved")]
    [InlineData("constraint")]
    [InlineData("owner")]
    [InlineData("platform")]
    [InlineData("origin")]
    [InlineData("future")]
    [InlineData("expired")]
    [InlineData("missing")]
    [InlineData("algorithm")]
    [InlineData("history")]
    [InlineData("prior")]
    public async Task RejectsUntrustedPreview(string mutation)
    {
        using var fixture = new Candidate(repository);
        var update = fixture.Update;
        var state = fixture.State;
        var trust = fixture.Trust;
        switch (mutation)
        {
            case "withdrawn": trust = trust with { WithdrawnKeys = [update.SigningFingerprint] }; break;
            case "unapproved": trust = trust with { SigningFingerprints = [] }; break;
            case "constraint": update = update with { MaxAgeSeconds = 60 }; break;
            case "owner": trust = trust with { OwnerApprovalReference = "different" }; break;
            case "platform": update = update with { Platform = "linux/arm64", Repository = update.Repository.Replace("x86_64", "aarch64") }; break;
            case "origin": state = state with { IndexUri = "https://unapproved.example/APKINDEX.tar.gz" }; break;
            case "future": state = state with { AcquiredUtc = DateTimeOffset.UtcNow.AddHours(1) }; break;
            case "expired": state = state with { AcquiredUtc = DateTimeOffset.UtcNow.AddDays(-2) }; break;
            case "missing": state = state with { AcquiredUtc = default }; break;
            case "algorithm": trust = trust with { SigningAlgorithms = [] }; break;
            case "history": state = state with { FirstUse = false }; break;
            case "prior": state = state with { PreviousReceiptDigest = state.SnapshotDigest }; break;
        }
        var ex = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve(update, state, trust));
        Assert.Equal(mutation is "history" or "prior" ? KeycloakFailureCode.Conflict : KeycloakFailureCode.ProvenanceRejected, ex.Code);
        Assert.DoesNotContain(fixture.Image.Root, ex.Message);
    }

    /// <summary>Even a host-supplied exact digest list cannot skip recomputation on private capture copies.</summary>
    [Fact]
    public async Task CaptureRequiresResolutionAndRechecksSignedBytes()
    {
        using var fixture = new Candidate(repository);
        var candidate = await fixture.Resolve();
        var path = fixture.Path("snapshot");
        var ex = await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
            KeycloakSecurity.CaptureAsync(candidate.Recipe, fixture.Trust, candidate.Bindings, path));
        Assert.Equal(KeycloakFailureCode.ProvenanceRejected, ex.Code);
        var apk = fixture.Path("apk-busybox");
        var bytes = File.ReadAllBytes(apk);
        bytes[^12] ^= 1;
        File.WriteAllBytes(apk, bytes);
        var digest = KeycloakSecurity.Hash(bytes);
        var forged = candidate with
        {
            Recipe = candidate.Recipe with
            {
                MaterialReferences = [.. candidate.Recipe.MaterialReferences.Select(m => m.Id == "apk-busybox" ? m with { Sha256 = digest } : m)]
            }
        };
        var rejected = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve());
        Assert.Equal(KeycloakFailureCode.DigestMismatch, rejected.Code);
        await Assert.ThrowsAsync<KeycloakSecurityException>(() => KeycloakSecurity.CaptureAsync(forged, fixture.Trust, path));
        await Assert.ThrowsAsync<KeycloakSecurityException>(() => KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, path));
        Assert.False(Directory.Exists(path));
    }

    /// <summary>Reject changed signed indexes even with a matching acquisition digest. Cancellation and missing inputs stay distinct.</summary>
    [Fact]
    public async Task BadSignatureMissingPackageAndCancellationAreDistinct()
    {
        using var fixture = new Candidate(repository);
        var stopped = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve(token: new CancellationToken(true)));
        AssertCancelled(stopped, KeycloakSafePhase.Acquisition);
        File.Delete(fixture.Path("apk-zlib"));
        var missing = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve());
        Assert.Equal(KeycloakFailureCode.MaterialUnavailable, missing.Code);
        Assert.DoesNotContain(fixture.Image.Root, missing.ToString(), StringComparison.Ordinal);
        Assert.Null(missing.InnerException);
        var bytes = File.ReadAllBytes(fixture.Path("apk-index"));
        bytes[^12] ^= 1;
        File.WriteAllBytes(fixture.Path("apk-index"), bytes);
        var invalid = await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
            fixture.Resolve(state: fixture.State with { SnapshotDigest = KeycloakSecurity.Hash(bytes) }));
        Assert.Equal(KeycloakFailureCode.ProvenanceRejected, invalid.Code);
    }

    /// <summary>Cancellation at the candidate boundary reports a safe failure before creating any snapshot.</summary>
    [Fact]
    public async Task CancelledCandidateCaptureLeavesNoSnapshot()
    {
        using var fixture = new Candidate(repository);
        var candidate = await fixture.Resolve();
        var destination = fixture.Path("cancelled-snapshot");
        var stopped = await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
            KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, destination, new CancellationToken(true)));
        AssertCancelled(stopped, KeycloakSafePhase.Capture);
        Assert.DoesNotContain(destination, stopped.ToString(), StringComparison.Ordinal);
        Assert.False(Path.Exists(destination));
    }

    private static void AssertCancelled(KeycloakSecurityException stopped, KeycloakSafePhase phase)
    {
        Assert.Equal(KeycloakFailureCode.Cancelled, stopped.Code);
        Assert.Equal(phase, stopped.Phase);
        Assert.Equal(RuntimeUpdatePolicy.Template, stopped.OperationId);
        Assert.Equal(KeycloakEffectState.None, stopped.Effect);
        Assert.Equal(KeycloakRecoveryClass.NoRetry, stopped.Recovery);
        Assert.Null(stopped.InnerException);
    }

    /// <summary>Require a fresh policy for upstream changes and reject lower accepted revisions independently of the base.</summary>
    [Fact]
    public async Task SameUpstreamOnlyAndHighWaterAreEnforced()
    {
        using var fixture = new Candidate(repository);
        var first = await fixture.Resolve();
        using var plan = await KeycloakSecurity.CaptureAsync(first, fixture.Trust, fixture.Path("snapshot"));
        var history = fixture.AcceptedState(first, plan);
        var lower = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve(
            state: history with { HighWater = history.HighWater.SetItem("busybox", "1.37.0-r35") }));
        Assert.Equal(KeycloakFailureCode.Conflict, lower.Code);
        fixture.Replace("1.37.1-r0");
        var higher = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve());
        Assert.Equal(KeycloakFailureCode.Conflict, higher.Code);
        var policy = fixture.Update with
        {
            Packages = [.. fixture.Update.Packages.Select(p => p.Mode == "LatestRevision" ? p with { Mode = "MinimumVersion" } : p)]
        };
        var result = await fixture.Resolve(policy, trust: fixture.Approve(policy));
        Assert.Equal(3, result.Inventory.Count(x => x.Version == "1.37.1-r0"));
    }

    /// <summary>Canonical v1 defaults to Exact, rejects open JSON shapes and never changes the seed schema.</summary>
    [Fact]
    public void PolicyRoundTripsWithoutWeakeningExact()
    {
        using var fixture = new Candidate(repository);
        var bytes = fixture.Update.Write();
        using var policy = JsonDocument.Parse(bytes);
        Assert.Equal(new[]
        {
            "schemaVersion", "ownerApprovalReference", "seedRecipeSha256", "platform", "repository",
            "signingKeyName", "signingFingerprint", "algorithm", "maxAgeSeconds", "packages"
        }, policy.RootElement.EnumerateObject().Select(field => field.Name));
        var json = Encoding.UTF8.GetString(bytes);
        var implicitExact = json.Replace("\"mode\":\"Exact\",", "");
        Assert.NotEqual(json, implicitExact);
        Assert.Equal(bytes, RuntimeUpdatePolicy.Read(Encoding.UTF8.GetBytes(implicitExact)).Write());
        Assert.Throws<JsonException>(() => RuntimeUpdatePolicy.Read(Encoding.UTF8.GetBytes("{\"schemaVersion\":1," + json[1..])));
        Assert.Throws<JsonException>(() => RuntimeUpdatePolicy.Read(Encoding.UTF8.GetBytes("{\"unknown\":1," + json[1..])));
        Assert.Throws<KeycloakSecurityException>(() => RuntimeUpdatePolicy.Read(Encoding.UTF8.GetBytes(json.Replace("Exact", "Any"))));
        var seed = KeycloakCanonicalJson.Write(fixture.Seed);
        Assert.Equal(seed, KeycloakCanonicalJson.Write(KeycloakCanonicalJson.ReadRecipe(seed)));
    }

    /// <summary>Exercise malformed closed policy shapes without trusting arbitrary key paths, algorithm names or branches.</summary>
    [Fact]
    public void ApprovalRequiresOneCompleteStableProfile()
    {
        using var fixture = new Candidate(repository);
        var good = fixture.Update;
        RuntimeUpdatePolicy[] invalid =
        [
            good with { SchemaVersion = 2 }, good with { OwnerApprovalReference = "" },
            good with { SeedRecipeSha256 = "00" }, good with { SigningFingerprint = "bad" },
            good with { MaxAgeSeconds = 0 }, good with { MaxAgeSeconds = 86401 },
            good with { SigningKeyName = "" }, good with { SigningKeyName = "private.pem" },
            good with { SigningKeyName = "../test.rsa.pub" }, good with { Algorithm = "unreviewed" },
            good with { Repository = "https://fixtures.example/alpine/edge/main/x86_64/" },
            good with { Packages = [] }, good with { Packages = [good.Packages[0], .. good.Packages] },
            good with { Packages = [good.Packages[0] with { Origin = "other" }, .. good.Packages.Skip(1)] }
        ];
        foreach (var policy in invalid)
            Assert.Equal(KeycloakFailureCode.Invalid, Assert.Throws<KeycloakSecurityException>(() => policy.Write()).Code);
        Assert.Throws<ArgumentException>(() => (good with { Platform = "windows/amd64" }).Write());
        Assert.Throws<JsonException>(() => RuntimeUpdatePolicy.Read(new byte[1048577]));
        Assert.Throws<JsonException>(() => RuntimeUpdatePolicy.Read("null"u8));
        Assert.Equal(good.Write(), (good with { Packages = [.. good.Packages.Reverse()] }).Write());
    }

    /// <summary>Signed APK identity and dependencies must match the index, regardless of a valid package signature.</summary>
    [Fact]
    public void PackageControlRequiresExactMembership()
    {
        using var fixture = new Candidate(repository);
        var key = fixture.PublicKey;
        var limits = fixture.Seed.ResourceLimits;
        var index = File.ReadAllBytes(fixture.Path("apk-index"));
        var expected = AlpineRepository.Index(index, key, fixture.Update, limits, default).Single(x => x.Name == "busybox");
        var bytes = File.ReadAllBytes(fixture.Path("apk-busybox"));
        AlpinePackage[] rejected =
        [
            expected with { Name = "foreign" }, expected with { Version = "1.37.0-r35" },
            expected with { Architecture = "aarch64" }, expected with { Origin = "other" },
            expected with { Dependencies = ["extra"] }, expected with { Provides = [] },
            expected with { Size = bytes.Length + 1 }, expected with { Checksum = "unlisted" }
        ];
        foreach (var item in rejected)
            Assert.Throws<InvalidDataException>(() => AlpineRepository.Package(bytes, item, key, fixture.Update, limits, default));
        var rejectedLimits = limits with { MaxArchiveExpandedBytes = 256 };
        Assert.Throws<InvalidDataException>(() => AlpineRepository.Index(index, key, fixture.Update, rejectedLimits, default));
        Assert.Throws<InvalidDataException>(() => AlpineRepository.Index([0], key, fixture.Update, limits, default));
        Assert.Throws<InvalidDataException>(() => AlpineRepository.Inventory("P:p\nP:q"u8.ToArray(), true, default));
        Assert.Throws<InvalidDataException>(() => AlpineRepository.Inventory("P:p"u8.ToArray(), true, default));
        Assert.Throws<InvalidDataException>(() => AlpineRepository.Inventory("invalid"u8.ToArray(), true, default));
        Assert.Throws<InvalidDataException>(() => AlpineRepository.Inventory([], true, default));
        Assert.Empty(AlpineRepository.Inventory("P:unmanaged"u8.ToArray(), false, default));
    }

    /// <summary>Test signer and algorithm mismatches fail at the signature boundary, including malformed public keys.</summary>
    [Fact]
    public void IndexRequiresApprovedKeyAndAlgorithm()
    {
        using var fixture = new Candidate(repository);
        using var other = new AlpineFixture();
        Assert.NotEqual(fixture.PublicKey, other.Key);
        var index = File.ReadAllBytes(fixture.Path("apk-index"));
        var update = fixture.Update;
        Reject(other.Key, update);
        Reject(other.Key, update with { SigningFingerprint = KeycloakSecurity.Hash(other.Key) });
        Reject([0], update with { SigningFingerprint = KeycloakSecurity.Hash([0]) });
        Reject(fixture.PublicKey, update with { Algorithm = "RSA" });
        Reject(fixture.PublicKey, update with { Algorithm = "RSA512" });
        Reject(fixture.PublicKey, update with { SigningKeyName = "another.rsa.pub" });

        void Reject(byte[] key, RuntimeUpdatePolicy policy)
        {
            var failure = Assert.Throws<KeycloakSecurityException>(() =>
                AlpineRepository.Index(index, key, policy, fixture.Seed.ResourceLimits, default));
            Assert.Equal(KeycloakFailureCode.ProvenanceRejected, failure.Code);
        }
    }

    /// <summary>Changing the exact zlib hash or accepting incomplete history must never yield a resolution.</summary>
    [Fact]
    public async Task RejectsUnapprovedExactBytesAndPartialHistory()
    {
        using var fixture = new Candidate(repository);
        var changed = fixture.Update with
        {
            Packages = [.. fixture.Update.Packages.Select(p => p.Name == "zlib" ? p with { Sha256 = new string('a', 64) } : p)]
        };
        var failure = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve(changed, trust: fixture.Approve(changed)));
        Assert.Equal(KeycloakFailureCode.DigestMismatch, failure.Code);
        var incomplete = fixture.State with { FirstUse = false, PreviousReceiptDigest = new string('a', 64) };
        var history = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve(state: incomplete));
        Assert.Equal(KeycloakFailureCode.Conflict, history.Code);
    }

    private static DockerInspectionCommand Command(TinyImageFixture fixture) => (args, token) =>
    {
        token.ThrowIfCancellationRequested();
        if (args[0] == "image" && args[1] == "save")
            File.Copy(fixture.ArchivePath, args[3]);
        return Task.FromResult(args[0] switch
        {
            "version" => DockerInspectionTests.Observation("29.7.2"),
            "start" => DockerInspectionTests.Observation("Keycloak 26.8.2"),
            _ => DockerInspectionTests.Reply(args, fixture.InspectionImage, fixture.InspectionImage.ManifestDigest)
        });
    };

    private sealed class Candidate : IDisposable
    {
        private readonly AlpineFixture signer;
        private readonly string arch;
        internal byte[] PublicKey => signer.Key;
        internal TinyImageFixture Image { get; }
        internal RuntimeUpdatePolicy Update { get; }
        internal RuntimeUpdateState State { get; private set; } = null!;
        internal KeycloakMaterialTrustPolicy Trust { get; }
        internal KeycloakSecurityRecipe Seed { get; }
        internal KeycloakCaptureInputs Inputs { get; }
        internal string Path(string id) => TestPathUtils.PathUnder(Image.Root, id);

        internal IReadOnlyList<TinyImageFixture.Layer> RuntimeLayers { get; } = [];

        /// <summary>Creates a private image and input tree using the class-owned repository signer.</summary>
        internal Candidate(AlpineFixture signer, string architecture = "amd64", TinyImageFixture.Layer? modules = null,
            string reference = "docker.io/library/amazoncorretto", Action<Dictionary<string, byte[]>>? configureBase = null,
            string? retainedBinshControl = null)
        {
            this.signer = signer;
            arch = RuntimeUpdatePolicy.Architecture("linux/" + architecture);
            var snapshot = retainedBinshControl is null
                ? signer.CopyBaseline(arch)
                : signer.Snapshot(arch, binshControlArchitecture: retainedBinshControl);
            var initial = RuntimeFiles(arch, signer.Key, retainedBinshControl is null ? null : snapshot.Records);
            configureBase?.Invoke(initial);
            Image = TinyImageFixture.Create(runtimeFiles: initial, architecture: architecture, runtimeDirectories: true);
            RuntimeLayers = Image.Layers;
            var repository = $"https://fixtures.example/alpine/v3.24/main/{arch}/";
            State = new(repository + "APKINDEX.tar.gz", "", DateTimeOffset.UtcNow, true, null, ImmutableDictionary<string, string>.Empty);
            WriteSnapshot(snapshot, "1.37.0-r34");
            var key = KeycloakSecurity.Hash(signer.Key);
            var image = Image.Recipe.RuntimeFrontendOciIdentities.Single() with { Id = "runtime" };
            var fixedMaterials = Image.Recipe.MaterialReferences
                .Where(m => m.Id is "index" or "archive-bytes" or "frontend-index" or "frontend-bytes").ToList();
            if (modules is not null)
            {
                // Give the runtime its own pins. Neither the frontend nor the source gets the large member.
                using var runtime = TinyImageFixture.Create(runtimeFiles: initial, architecture: architecture, prefix: [modules], runtimeDirectories: true);
                RuntimeLayers = runtime.Layers;
                image = runtime.Recipe.RuntimeFrontendOciIdentities.Single() with
                {
                    Id = "runtime",
                    Reference = reference,
                    IndexMaterialId = "corretto-index",
                    ArchiveMaterialId = "runtime-oci"
                };
                foreach (var (id, path) in new[] { ("corretto-index", runtime.MaterialPaths["index"]), ("runtime-oci", runtime.ArchivePath) })
                {
                    File.Copy(path, Path(id));
                    fixedMaterials.Add(new(id, "", Digest(id), new FileInfo(path).Length) { CapturedHostInput = true });
                }
            }
            var rules = RuntimeUpdatePolicy.Names.Select(name => name switch
            {
                "libcrypto3" or "libssl3" => new RuntimePackageConstraint(name, "openssl", "3.5.10-r0", "MinimumVersion"),
                "zlib" => new(name, name, "1.4-r0", Sha256: Digest("apk-zlib")),
                _ => new(name, "busybox", "1.37.0-r34", "LatestRevision")
            }).ToImmutableArray();
            var profile = new RuntimeProfile("runtime", "1", RuntimeUpdatePolicy.Template, ["keycloak-26.8.2"])
            {
                RuntimeOciIdentities = [image],
                RepositorySnapshots = [new("alpine", State.IndexUri, State.SnapshotDigest, key, "v3.24", ["main"], [arch])
                {
                    KeyringMaterialId = image.ArchiveMaterialId,
                    PackageIndexMaterialIds = ImmutableDictionary<string, string>.Empty.Add("APKINDEX.tar.gz", "apk-index")
                }],
                RequiredPackages = [.. rules.Select(x => new RuntimePackageSpec(x.Name, x.Version, Digest("apk-" + x.Name), arch)
                    { MaterialId = "apk-" + x.Name })],
                RemovedPackages = [],
                ExpectedObservations = ["nonroot"]
            };
            var materials = fixedMaterials
                .Concat(RuntimeUpdatePolicy.Names.Select(x => "apk-" + x).Append("apk-index")
                    .Select(id => new KeycloakMaterialReference(id, "", Digest(id), 1048576) { CapturedHostInput = true })).ToImmutableArray();
            Seed = Image.Recipe with
            {
                KeycloakVersion = "26.8.2",
                Mode = KeycloakRecipeMode.Security,
                SourceProfiles = profile.SupportedSourceProfiles,
                Operations = [new KeycloakOperation.RuntimeProfileOperation(profile)],
                MaterialReferences = materials,
                CapturedHostInputs = [.. materials.Select(x => x.Id)]
            };
            var seedDigest = KeycloakSecurity.Hash(KeycloakCanonicalJson.Write(Seed));
            Inputs = KeycloakCaptureInputs.Create(seedDigest, materials.Select(m =>
                new KeycloakLocalInputBinding(m.Id, Path(m.Id), m.Sha256, m.MaxBytes)));
            Update = new(1, "fixture-owner", seedDigest, Image.Image.Platform, repository, AlpineFixture.KeyName, key,
                "RSA256", 86400, rules);
            Trust = Approve(Update);
        }

        internal KeycloakMaterialTrustPolicy Approve(RuntimeUpdatePolicy update) => Image.Policy with
        {
            OwnerApprovalReference = update.OwnerApprovalReference,
            SigningAlgorithms = [update.Algorithm],
            SigningFingerprints = [update.SigningFingerprint],
            PermittedHttpsOrigins = ["https://fixtures.example/"],
            PermittedPathMappings = [update.Repository],
            MaterialSha256ByIdentity = Seed.MaterialReferences.Where(m => !m.Id.StartsWith("apk-", StringComparison.Ordinal))
                .ToImmutableDictionary(m => m.Id, m => m.Sha256, StringComparer.Ordinal)
                .Add(RuntimeUpdatePolicy.MaterialId, KeycloakSecurity.Hash(update.Write()))
        };

        internal void Replace(string version, bool busyboxUpgrade = false, bool noarchBinshIndex = false) =>
            WriteSnapshot(signer.Snapshot(arch, version, busyboxUpgrade: busyboxUpgrade, noarchBinshIndex: noarchBinshIndex), version);

        private void WriteSnapshot(AlpineFixture.SignedSnapshot snapshot, string version)
        {
            File.WriteAllBytes(Path("apk-index"), snapshot.Index);
            foreach (var name in RuntimeUpdatePolicy.Names)
            {
                var selected = name switch { "libssl3" or "libcrypto3" => "3.5.10-r0", "zlib" => "1.4-r0", _ => version };
                File.WriteAllBytes(Path("apk-" + name), snapshot.Packages[$"{name}-{selected}.apk"]);
            }
            State = State with { SnapshotDigest = KeycloakSecurity.Hash(snapshot.Index) };
        }

        internal RuntimeUpdateState AcceptedState(RuntimePackageResolution candidate, CapturedKeycloakPlan plan) =>
            State with
            {
                FirstUse = false,
                PreviousReceiptDigest = KeycloakSecurity.Hash(candidate.Write(plan.Digest)),
                HighWater = candidate.Inventory.Where(x => RuntimeUpdatePolicy.Names.Contains(x.Name)).ToImmutableDictionary(x => x.Name, x => x.Version)
            };

        internal Task<RuntimePackageResolution> Resolve(RuntimeUpdatePolicy? update = null, RuntimeUpdateState? state = null,
            KeycloakMaterialTrustPolicy? trust = null, CancellationToken token = default) =>
            KeycloakSecurity.ResolveRuntimePackagesAsync(Seed, trust ?? Trust, Inputs, update ?? Update, state ?? State, token);

        private string Digest(string id) => KeycloakSecurity.Hash(File.ReadAllBytes(Path(id)));
        public void Dispose() => Image.Dispose();
    }
}
