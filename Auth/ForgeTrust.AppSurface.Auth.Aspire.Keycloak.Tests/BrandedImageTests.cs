using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakOwnership;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

// testcard protects: independent approval, platform, complete theme bytes, wrapper and launch identity.
// fails_when: an unrelated image, stale baseline, missing public link or changed Docker observation is accepted.
// no_claim: synthetic in-process observations cannot establish a verified Alpine image or a rendered login.
public sealed class BrandedImageTests
{
    [Theory]
    [InlineData("approval")]
    [InlineData("plan")]
    [InlineData("theme-only")]
    [InlineData("source")]
    [InlineData("runtime")]
    [InlineData("runtime-template")]
    [InlineData("extra-runtime")]
    [InlineData("missing-runtime")]
    [InlineData("extra-profile")]
    [InlineData("version")]
    [InlineData("platform")]
    [InlineData("image")]
    [InlineData("wrapper")]
    [InlineData("missing-wrapper")]
    [InlineData("changed-wrapper")]
    [InlineData("missing-path")]
    [InlineData("missing-group")]
    [InlineData("missing-common")]
    [InlineData("split-common")]
    [InlineData("split-context")]
    [InlineData("extra-otel-member")]
    [InlineData("old-context")]
    [InlineData("missing-guava")]
    [InlineData("changed-mariadb-path")]
    [InlineData("original-api")]
    [InlineData("pristine-api")]
    [InlineData("derived-api")]
    [InlineData("unbound-derived")]
    [InlineData("remote-derived")]
    [InlineData("missing-observation")]
    [InlineData("missing-check")]
    [InlineData("changed-check")]
    [InlineData("baseline")]
    [InlineData("missing-origin")]
    [InlineData("wrong-origin")]
    [InlineData("secret")]
    [InlineData("http")]
    [InlineData("fragment")]
    [InlineData("query")]
    [InlineData("path")]
    public void RejectsUnqualifiedHandoffsBeforeDocker(string fault)
    {
        var error = Assert.Throws<AppSurfaceKeycloakException>(() => Orchard.Bind(fault));
        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidThemeConfiguration, error.Code);
        Assert.DoesNotContain("sensitive", error.ToString());
    }

    [Theory]
    [InlineData("theme")]
    [InlineData("repository")]
    [InlineData("stale-baseline")]
    [InlineData("changed-file")]
    [InlineData("extra-file")]
    public void RejectsAChangedThemeAtRegistration(string fault)
    {
        using var temp = new TempDirectory();
        var options = new AppSurfaceKeycloakOptions { SupervisedExecution = new(), RequireIdentitySeed = true };
        Orchard.Configure(options);
        options.Validate();
        var login = options.LoginTheme!;
        if (fault == "theme") options.LoginTheme = null;
        if (fault == "repository")
        {
            var other = AppSurfaceKeycloakImageReference.Parse("registry.example/other:26.8.2@" + Orchard.Manifest);
            login.BaseImage = other;
            options.SupervisedExecution.KeycloakImage = other.Value;
        }
        if (fault == "stale-baseline")
        {
            login.TemplateBaselineDirectory = temp.Path;
            var directory = Directory.CreateDirectory(TestPathUtils.PathUnder(temp.Path, "login"));
            File.WriteAllText(TestPathUtils.PathUnder(directory.FullName, "footer.ftl"), "outdated");
        }
        if (fault is "changed-file" or "extra-file")
        {
            foreach (var entry in AppSurfaceKeycloakThemeManifest.Create(login.Name, login.SourceDirectory).Files)
            {
                var path = TestPathUtils.PathUnder(temp.Path, entry.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(TestPathUtils.PathUnder(login.SourceDirectory, entry.RelativePath), path);
            }
            login.SourceDirectory = temp.Path;
            File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "login",
                fault == "changed-file" ? "footer.ftl" : "extra.css"), "drift");
        }
        var error = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);
        if (fault == "theme") Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, error.Code);
    }

    [Fact]
    public void BrandedLaunchRequiresBothTheRegisteredAndCurrentTheme()
    {
        var options = new AppSurfaceKeycloakOptions { SupervisedExecution = new(), RequireIdentitySeed = true };
        Orchard.Configure(options);
        var snapshot = options.CreateRegistrationSnapshot();
        var registered = Assert.IsType<AppSurfaceKeycloakThemeRegistrationState>(snapshot.Theme);
        var login = snapshot.Options.LoginTheme;
        var execution = snapshot.Options.SupervisedExecution!;
        AppSurfaceKeycloakSupervisedRun.VerifyBrandedTheme(registered, login, execution);

        Reject(null, login);
        Reject(registered, null);
        Reject(null, null);
        Reject(registered with { SourceDirectory = "sensitive" }, login);
        Reject(registered with { TemplateBaselineDigest = "sensitive" }, login);
        // A missing registration must stop the launch before any source is read or revalidated.
        Reject(null, new("invalid name", "sensitive", Orchard.Reference));

        void Reject(AppSurfaceKeycloakThemeRegistrationState? registration, AppSurfaceKeycloakThemeOptions? theme)
        {
            var error = Assert.Throws<AppSurfaceKeycloakException>(() =>
                AppSurfaceKeycloakSupervisedRun.VerifyBrandedTheme(registration, theme, execution));
            Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.OwnershipUnavailable, error.Code);
            Assert.DoesNotContain("sensitive", error.ToString());
        }
    }

    [Fact]
    public void OnlyTheReviewedTestVolumeCanBeReused()
    {
        var identity = new VolumeIdentity("fixture", "created", "/fixture", new(1, 2, 3, 4, 5));
        var volume = new SupervisedVolume(identity.Name, "local", "local", identity.CreatedAt, identity.Mountpoint);
        var fresh = Orchard.Bind();
        fresh.VerifyVolume("daemon", null);
        fresh.VerifyVolumeRoot(identity);
        RejectVolume(() => fresh.VerifyVolume("daemon", volume));
        var approved = Orchard.Bind(existing: new("daemon", identity));
        approved.VerifyVolume("daemon", volume);
        approved.VerifyVolumeRoot(identity);
        RejectVolume(() => approved.VerifyVolume("other", volume));
        RejectVolume(() => approved.VerifyVolume("daemon", null));
        RejectVolume(() => approved.VerifyVolume("daemon", volume with { Driver = "other" }));
        RejectVolume(() => approved.VerifyVolume("daemon", volume with { Scope = "global" }));
        RejectVolume(() => approved.VerifyVolume("daemon", volume with { Name = "legacy" }));
        RejectVolume(() => approved.VerifyVolume("daemon", volume with { CreatedAt = "later" }));
        RejectVolume(() => approved.VerifyVolume("daemon", volume with { Mountpoint = "/other" }));
        RejectVolume(() => approved.VerifyVolumeRoot(null));
        RejectVolume(() => approved.VerifyVolumeRoot(identity with { Root = new(1, 2, 3, 4, 6) }));
    }

    [Fact]
    public void MalformedVolumeReviewsCannotMatchMissingOrEquallyIncompleteObservations()
    {
        var identity = new VolumeIdentity("fixture", "created", "/sensitive", new(1, 2, 3, 4, 5));
        var volume = new SupervisedVolume(identity.Name, "local", "local", identity.CreatedAt, identity.Mountpoint);
        var missing = Orchard.Bind(existing: new("daemon", null!));
        RejectVolume(() => missing.VerifyVolume("daemon", volume));
        RejectVolume(() => missing.VerifyVolumeRoot(null));
        var unnamed = Orchard.Bind(existing: new("daemon", identity with { Name = null! }));
        RejectVolume(() => unnamed.VerifyVolume("daemon", null));
        RejectVolume(() => unnamed.VerifyVolume("daemon", volume with { Name = null! }));
        var noRoot = identity with { Root = null! };
        var incomplete = Orchard.Bind(existing: new("daemon", noRoot));
        RejectVolume(() => incomplete.VerifyVolume("daemon", volume));
        RejectVolume(() => incomplete.VerifyVolumeRoot(noRoot));
    }

    [Theory]
    [InlineData(" ", "fixture", "created", "/fixture")]
    [InlineData("daemon", "bad/name", "created", "/fixture")]
    [InlineData("daemon", "fixture", " ", "/fixture")]
    [InlineData("daemon", "fixture", "created", null)]
    [InlineData("daemon", "fixture", "created", "")]
    [InlineData("daemon", "fixture", "created", "sensitive")]
    public void MatchingInvalidVolumeFieldsCannotAuthorizeReuse(string daemon, string name, string created, string? mount)
    {
        var identity = new VolumeIdentity(name, created, mount!, new(1, 2, 3, 4, 5));
        var image = Orchard.Bind(existing: new(daemon, identity));
        RejectVolume(() => image.VerifyVolume(daemon, new(name, "local", "local", created, mount!)));
    }

    private static void RejectVolume(Action verify)
    {
        var error = Assert.Throws<AppSurfaceKeycloakException>(verify);
        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidThemeConfiguration, error.Code);
        Assert.DoesNotContain("sensitive", error.ToString());
    }

    [Fact]
    public void RequiresTheLocalManifestAtEveryObservation()
    {
        var image = Orchard.Bind();
        image.VerifyLocalId(Orchard.Manifest);
        Assert.Throws<AppSurfaceKeycloakException>(() => image.VerifyLocalId("sha256:" + new string('c', 64)));
        Assert.False(AppSurfaceKeycloakSupervisedRun.HasQualifiedKeycloakImageIdentity(Orchard.Reference.Value));
        Assert.True(SupervisedKeycloakCredentialGuard.ContainsResolvedSecret(["orchard"], namedValues: image.Environment));
    }

    [Fact]
    public void RecoveryRequiresTheSchemaForTheWholeContainerRoster()
    {
        var anchor = new OwnedContainer(AnchorRole, "owner-anchor", "anchor", "runtime", "runtime-id",
            null, true, false, [], []);
        var staged = StagedOwner(anchor) with { OwnerFenceEstablished = true };
        Assert.True(staged.IsEligibleForRecovery());
        Assert.False((staged with { Schema = ActiveRecord.BrandedSchemaVersion }).IsEligibleForRecovery());

        var server = BrandedServer(Orchard.Bind());
        var launched = staged with { Containers = [anchor, server] };
        Assert.False(launched.IsEligibleForRecovery());
        var branded = launched with { Schema = ActiveRecord.BrandedSchemaVersion };
        Assert.True(branded.IsEligibleForRecovery());
        Assert.False((branded with { OwnerFenceEstablished = false }).IsEligibleForRecovery());
        // A deserialized null entry must neither hide the branded intent nor allow the marker to be cleared.
        Assert.False((branded with { Containers = [null!, server] }).IsEligibleForRecovery());
    }

    [Theory]
    [InlineData("Entrypoint")]
    [InlineData("Env")]
    public void BrandedInventoryRejectsEmptyLaunchFieldsEvenWhenTheServerStopped(string field)
    {
        var image = Orchard.Bind();
        var snapshot = JsonNode.Parse(InspectServer(BrandedServer(image), image))!;
        snapshot[0]!["Config"]![field] = new JsonArray();
        var json = snapshot.ToJsonString();

        SupervisedDockerInspectDecoder.ContainerState(json, "orchard", "id", "owner").RequireStoppedState();
        Assert.Throws<JsonException>(() => SupervisedDockerInspectDecoder.ContainerInventory(json, "orchard", "id", "owner"));
    }

    [Theory]
    [InlineData("wrapper")]
    [InlineData("extra-argument")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("changed")]
    [InlineData("malformed")]
    [InlineData("null")]
    [InlineData("image")]
    [InlineData("observed-image")]
    [InlineData("missing-proof")]
    [InlineData("valid")]
    public void RecoveryUsesTheSameWrapperSettingsAndImageProof(string change)
    {
        var image = Orchard.Bind();
        var intent = BrandedServer(image);
        var marker = JsonSerializer.SerializeToNode(intent)!.AsObject();
        Assert.DoesNotContain("https://", marker.ToJsonString());
        var snapshot = JsonNode.Parse(InspectServer(intent, image))!;
        var config = snapshot[0]!["Config"]!;
        var entrypoint = config["Entrypoint"]!.AsArray();
        var environment = config["Env"]!.AsArray();
        const string terms = "APPSURFACE_TERMS_URL=https://orchard.example/terms/";
        var termsEntry = Assert.Single(environment, item => item?.GetValue<string>() == terms)!;
        switch (change)
        {
            case "wrapper": entrypoint[0] = "/opt/keycloak/bin/kc.sh"; break;
            case "extra-argument": entrypoint.Add("start-dev"); break;
            case "missing": environment.Remove(termsEntry); break;
            case "duplicate": environment.Add(terms); break;
            case "changed": termsEntry.ReplaceWith(terms + "?unexpected"); break;
            case "malformed": environment.Add("APPSURFACE_TERMS_URL"); break;
            case "null": environment.Add(null); break;
            case "image": marker[nameof(OwnedContainer.ImageId)] = "different"; break;
            case "observed-image": snapshot[0]!["Image"] = "different"; break;
            case "missing-proof": Assert.True(marker.Remove(nameof(OwnedContainer.BrandedLaunchDigest))); break;
        }

        var restored = marker.Deserialize<OwnedContainer>()!;
        var owner = StagedOwner(restored);
        Assert.False(owner.IsEligibleForRecovery());
        Assert.Equal(change is not ("image" or "missing-proof"),
            (owner with { Schema = ActiveRecord.BrandedSchemaVersion }).IsEligibleForRecovery());

        // Malformed launch settings must fail inventory decoding even when the server has stopped.
        var json = snapshot.ToJsonString();
        if (change is "wrapper" or "extra-argument" or "missing" or "duplicate" or "malformed" or "null")
        {
            SupervisedDockerInspectDecoder.ContainerState(json, "orchard", "id", "owner").RequireStoppedState();
            Assert.Throws<JsonException>(() => SupervisedDockerInspectDecoder.ContainerInventory(json, "orchard", "id", "owner"));
            return;
        }

        var actual = SupervisedDockerInspectDecoder.ContainerInventory(json, "orchard", "id", "owner");
        actual.State.RequireStoppedState();
        var profile = new SupervisedKeycloakContainerProfile(restored);
        Assert.Equal(change == "valid", profile.Matches(actual.Profile));
    }

    private static ActiveRecord StagedOwner(OwnedContainer container) =>
        ActiveRecord.CreateReservation("owner", "daemon", "volume", "/fixture", 2, 1) with
        {
            Volume = new("volume", "created", "/fixture", new(1, 2, 3, 4, 5)),
            Containers = [container],
            StagingComplete = true
        };

    private static OwnedContainer BrandedServer(SupervisedKeycloakBrandedImage image) =>
        new(ServerRole, "orchard", "id", Orchard.Manifest, Orchard.Manifest, "anchor", false, true, [], [])
        { HistoricalServerUser = true, BrandedLaunchDigest = image.ExpectedLaunchDigest };

    private static string InspectServer(OwnedContainer intent, SupervisedKeycloakBrandedImage image)
    {
        var args = new SupervisedKeycloakContainerProfile(intent).CreateArguments("owner", false, ["start-dev"], image.Environment);
        return SyntheticDockerCreateProjection.FromArguments("id", Orchard.Manifest, args).InspectJson("exited", 0, 0);
    }
}

/// <summary>Test-only handoff with real fixture file hashes and explicitly synthetic plan and image identities.</summary>
internal static class Orchard
{
    internal const string Manifest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Platform = "linux/arm64";
    private const string Wrapper = "/opt/keycloak/bin/appsurface-entrypoint.sh";
    internal static readonly AppSurfaceKeycloakImageReference Reference =
        AppSurfaceKeycloakImageReference.Parse("registry.example/orchard:26.8.2@" + Manifest);
    private static readonly string Root = TestPathUtils.PathUnder(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory),
        "tests", "keycloak-identity-feasibility", "branded-image");
    internal static readonly string Theme = TestPathUtils.PathUnder(Root, "theme");

    internal static void Configure(AppSurfaceKeycloakOptions options, SupervisedKeycloakVolumeReview? existing = null)
    {
        options.SupervisedExecution!.KeycloakImage = Reference.Value;
        options.SupervisedExecution.BrandedImage = Bind(existing: existing);
        options.LoginTheme = new("orchard", Theme, Reference)
        {
            Platform = Platform,
            TemplateBaselineDirectory = TestPathUtils.PathUnder(Root, "baseline")
        };
    }

    internal static SupervisedKeycloakBrandedImage Bind(string? fault = null, SupervisedKeycloakVolumeReview? existing = null)
    {
        var planDigest = new string('a', 64);
        var other = new string('c', 64);
        var review = new SupervisedKeycloakImageReview(fault == "approval" ? other : planDigest, Reference,
            fault switch
            {
                "secret" => "https://sensitive@orchard.example",
                "wrong-origin" => "https://other.example",
                "http" => "http://orchard.example",
                "query" => "https://orchard.example/?sensitive",
                "fragment" => "https://orchard.example#sensitive",
                "path" => "https://orchard.example/extra",
                _ => "https://orchard.example"
            }, fault == "missing-origin" ? "" : "https://help.orchard.example", existing);
        var source = new KeycloakImageIdentity(fault == "source" ? Manifest :
            "sha256:7e66a96e4739239070aeaf72e4c5decf0f7f682cfc725b9f7ea2b336eaba38b3", Manifest, Platform);
        var runtime = new OciIdentity("docker.io/library/amazoncorretto:21-alpine", fault == "runtime" ? Manifest :
            "sha256:600e99e39da14b6a909027a924136c423e9334cb7347a8a77d5908bdaa3011b7")
        { Id = "runtime", Platform = Platform };
        var profile = RuntimeProfile.Create("runtime", "1", fault == "runtime-template" ? "other" : "corretto-alpine", ["keycloak-26.8.2"]) with
        {
            RuntimeOciIdentities = fault == "extra-runtime" ? [runtime, runtime] : [runtime]
        };
        var inputs = AppSurfaceKeycloakThemeManifest.Create("orchard", Theme).Files.Select(file =>
            new KeycloakThemeInput(file.RelativePath, file.Sha256, null, null)
            { DestinationPath = "/opt/keycloak/themes/orchard/" + file.RelativePath }).ToList();
        if (fault != "missing-wrapper")
            inputs.Add(new("wrapper", fault == "changed-wrapper" ? other : Hash("entrypoint.sh"), null, null) { DestinationPath = Wrapper });
        if (fault == "missing-path") inputs[0] = inputs[0] with { DestinationPath = null };
        var repair = new OpenTelemetryApiRepair(new string('1', 64), new string('2', 64), new string('3', 64));
        var operations = Java(fault, repair).ToList();
        if (fault != "missing-runtime") operations.Add(new KeycloakOperation.RuntimeProfileOperation(profile));
        if (fault == "extra-profile") operations.Add(new KeycloakOperation.RuntimeProfileOperation(profile));
        var recipe = KeycloakSecurityRecipe.Create(1, source, [], operations,
            KeycloakRecipeMode.Security, inputs, ["derived"]) with
        {
            MaterialReferences = [
                new("pristine", "https://example.org/api.jar", fault == "pristine-api" ? other : repair.PristineSha256, 8192),
                new("derived", "", fault == "unbound-derived" ? other : repair.DerivedSha256, 8192)
                    { CapturedHostInput = fault != "remote-derived" }
            ],
            KeycloakVersion = fault == "version" ? "26.7.2" : "26.8.2",
            EntrypointPath = fault == "wrapper" ? "/bin/sh" : Wrapper,
            TemplateBaseline = new("/opt/keycloak/themes.jar", other,
                fault == "baseline" ? "theme/base/login/login.ftl" : "theme/base/login/footer.ftl",
                Hash("baseline/login/footer.ftl"), "baseline")
        };
        var snapshot = new SnapshotHandle(Root, planDigest, [], new string('d', 64), new string('e', 64));
        using var plan = new CapturedKeycloakPlan(snapshot, recipe,
            KeycloakMaterialTrustPolicy.Create("fixture", "fixture", [], [], [], [], [], [], [], []));
        var image = new KeycloakInspectionImage(fault == "image" ? "sha256:" + other : Manifest, "sha256:" + other,
            fault == "platform" ? "linux/amd64" : Platform, [Manifest]);
        var checks = inputs.Where(input => input.DestinationPath is not null && (fault != "missing-check" || input.Id != "wrapper")).Select(input =>
            new KeycloakObservedCheck("file:" + input.DestinationPath!.TrimStart('/'), "sha256:" + input.Sha256,
                "sha256:" + (fault == "changed-check" ? other : input.Sha256))).ToList();
        foreach (var jar in operations.OfType<KeycloakOperation.ArtifactReplacementGroupOperation>()
            .SelectMany(operation => operation.Group.Replacements).Select(item => item.Replacement)
            .Where(jar => fault != "missing-observation" || jar.Sha256 != repair.DerivedSha256))
        {
            checks.Add(new("file:" + jar.Destination.TrimStart('/'), "sha256:" + jar.Sha256, "sha256:" + jar.Sha256));
        }
        var evidence = new VerifiedKeycloakImageEvidence(fault == "plan" ? other : planDigest, image,
            fault == "theme-only" ? KeycloakRecipeMode.ThemeOnly : KeycloakRecipeMode.Security, checks, plan);
        return SupervisedKeycloakBrandedImage.Bind(review, plan, evidence, repair);
    }

    private static IEnumerable<KeycloakOperation> Java(string? fault, OpenTelemetryApiRepair repair)
    {
        ArtifactReplacement Jar(string group, string artifact, string from, string to, char digest)
        {
            var path = $"/opt/keycloak/lib/lib/main/{group}.{artifact}-{from}.jar";
            var api = artifact == "opentelemetry-api";
            if (artifact == "mariadb-java-client" && fault == "changed-mariadb-path") path += ".old";
            return new(new(new(group, artifact, from, null, "jar"),
                    api && fault != "original-api" ? repair.OriginalSha256 : new string('a', 64), "", path),
                new(new(group, artifact, to, null, "jar"),
                    api && fault != "derived-api" ? repair.DerivedSha256 : new string(digest, 64), "", path));
        }

        static KeycloakOperation Group(string name, params ArtifactReplacement[] jars) =>
            new KeycloakOperation.ArtifactReplacementGroupOperation(
                ArtifactReplacementGroup.Create(name, jars, jars.Select(jar => jar.Replacement.Coordinate)));
        var guava = Jar("com.google.guava", "guava", "33.6.0-jre", "33.7.2-jre", '4');
        var api = Jar("io.opentelemetry", "opentelemetry-api", "1.62.0", "1.67.0", '6');
        var common = Jar("io.opentelemetry", fault == "missing-common" ? "other" : "opentelemetry-common", "1.62.0", "1.67.0", '7');
        var context = Jar("io.opentelemetry", "opentelemetry-context", "1.62.0", fault == "old-context" ? "1.63.0" : "1.67.0", '8');
        // Keep every coordinate and observation valid while breaking only the reviewed replacement group.
        if (fault == "split-common") (common, guava) = (guava, common);
        if (fault == "split-context") (context, guava) = (guava, context);
        if (fault is not ("missing-guava" or "extra-otel-member"))
            yield return Group("guava", guava);
        yield return Group("mariadb", Jar("org.mariadb.jdbc", "mariadb-java-client", "3.5.10", "3.5.11", '5'));
        if (fault != "missing-group")
            yield return fault == "extra-otel-member"
                ? Group("otel", api, common, context, guava)
                : Group("otel", api, common, context);
    }

    private static string Hash(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(TestPathUtils.PathUnder(Root, path))));
}
