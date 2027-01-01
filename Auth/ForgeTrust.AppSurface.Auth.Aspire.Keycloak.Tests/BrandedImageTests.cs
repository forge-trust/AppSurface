using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakOwnership;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests.BrandedFixture;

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
    [InlineData("runtime-version")]
    [InlineData("wrong-runtime-platform")]
    [InlineData("retired-tag")]
    [InlineData("extra-runtime")]
    [InlineData("missing-runtime")]
    [InlineData("extra-profile")]
    [InlineData("version")]
    [InlineData("platform")]
    [InlineData("image")]
    [InlineData("source-manifest")]
    [InlineData("duplicate-source")]
    [InlineData("observed-index")]
    [InlineData("observed-manifest")]
    [InlineData("observed-platform")]
    [InlineData("wrapper")]
    [InlineData("missing-wrapper")]
    [InlineData("changed-wrapper")]
    [InlineData("missing-path")]
    [InlineData("missing-group")]
    [InlineData("archive-instead-of-group")]
    [InlineData("wrong-operation-id")]
    [InlineData("wrong-group-id")]
    [InlineData("missing-common")]
    [InlineData("split-common")]
    [InlineData("split-context")]
    [InlineData("wrong-otel-order")]
    [InlineData("extra-otel-member")]
    [InlineData("old-context")]
    [InlineData("changed-original-common")]
    [InlineData("changed-original-context")]
    [InlineData("missing-source-guava")]
    [InlineData("changed-source-guava")]
    [InlineData("missing-source-mariadb")]
    [InlineData("changed-source-mariadb")]
    [InlineData("missing-source-services")]
    [InlineData("changed-source-services")]
    [InlineData("missing-source-themes")]
    [InlineData("changed-source-themes")]
    [InlineData("original-api")]
    [InlineData("wrong-repair-source")]
    [InlineData("pristine-api")]
    [InlineData("derived-api")]
    [InlineData("unbound-derived")]
    [InlineData("remote-derived")]
    [InlineData("missing-observation")]
    [InlineData("missing-check")]
    [InlineData("changed-check")]
    [InlineData("baseline")]
    [InlineData("baseline-path")]
    [InlineData("baseline-archive")]
    [InlineData("absent-baseline")]
    [InlineData("observed-baseline")]
    [InlineData("missing-origin")]
    [InlineData("runtime-config")]
    [InlineData("wrong-expected-config")]
    [InlineData("runtime-handoff")]
    [InlineData("runtime-platform")]
    [InlineData("missing-baseline-check")]
    [InlineData("stale-baseline-check")]
    [InlineData("stale-pin")]
    [InlineData("duplicate-check")]
    [InlineData("extra-bin")]
    [InlineData("extra-metadata")]
    [InlineData("unrelated-theme")]
    [InlineData("missing-template")]
    [InlineData("extra-jar")]
    [InlineData("alias-original")]
    [InlineData("alias-pristine")]
    [InlineData("alias-derived")]
    [InlineData("derived-url")]
    [InlineData("missing-binding")]
    [InlineData("changed-coordinate")]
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
    [InlineData("null-review")]
    [InlineData("null-image")]
    [InlineData("null-profile")]
    [InlineData("null-plan")]
    [InlineData("null-evidence")]
    [InlineData("null-repair")]
    public void IncompleteHandoffPreservesThePreviouslyApprovedImage(string fault)
    {
        var execution = new AppSurfaceKeycloakSupervisedOptions();
        var approved = Orchard.Bind(execution: execution);
        var error = Assert.Throws<AppSurfaceKeycloakException>(() => Harbor.Bind(fault, execution: execution));
        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidThemeConfiguration, error.Code);
        Assert.Same(approved, execution.BrandedImage);
        Assert.Equal(Orchard.Reference.Value, execution.KeycloakImage);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/bin/sh")]
    [InlineData("/opt/keycloak/bin/kc.sh")]
    [InlineData("/opt/keycloak/bin/../harbor-entrypoint.sh")]
    [InlineData("/opt/keycloak/bin/harbor-entrypoint.sh -c sensitive")]
    [InlineData("/opt/keycloak/bin/harbor-entrypoint.sh\n")]
    [InlineData("/opt/keycloak/bin/other-entrypoint.sh")]
    public void RejectsUnregisteredOrUnsafeWrapperPaths(string? wrapper) =>
        RejectApproval(Harbor.Profile with { EntrypointPath = wrapper! });

    [Theory]
    [InlineData("KC")]
    [InlineData("KCRAW")]
    [InlineData("JAVA")]
    [InlineData("JDK")]
    [InlineData("OTEL")]
    [InlineData("QUARKUS")]
    [InlineData("HARBOR=secret")]
    [InlineData("HARBOR_OTHER")]
    [InlineData("harbor")]
    [InlineData("HARBOR\n")]
    [InlineData("1NAME")]
    [InlineData("")]
    [InlineData(null)]
    public void RejectsArbitraryOrReservedSettingNames(string? prefix) =>
        RejectApproval(Harbor.Profile with { SettingPrefix = prefix! });

    [Theory]
    [InlineData("https://legal.harbor.example:443")]
    [InlineData("https://legal.harbor.example/")]
    [InlineData("https://legal.harbor.example.")]
    [InlineData("https://legal.harbor.example\n")]
    [InlineData("https://legal.harbor.example?")]
    [InlineData("https://legal.harbor.example/#")]
    [InlineData("https://LEGAL.harbor.example")]
    [InlineData("https://user:sensitive@legal.harbor.example")]
    [InlineData("https://*.harbor.example")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://[::1]")]
    [InlineData("https://harbor.localhost")]
    [InlineData(null)]
    public void RejectsNoncanonicalPublicOrigins(string? origin)
    {
        RejectApproval(Harbor.Profile with { LegalOrigin = origin! });
        RejectApproval(Harbor.Profile with { SupportOrigin = origin! });
    }

    [Fact]
    public void RejectsSwappedProfilesAndUnsupportedTemplateDestinations()
    {
        RejectApproval(Orchard.Profile);
        RejectApproval(Harbor.Profile with { ThemeName = null! });
        RejectApproval(Harbor.Profile with { ThemeName = "../harbor" });
        RejectApproval(Harbor.Profile with { ThemeName = "orchard" });
        RejectApproval(Harbor.Profile with { TemplatePath = "login/footer.ftl" });
        RejectApproval(Harbor.Profile with { TemplatePath = "login/other.ftl" });
        RejectApproval(Harbor.Profile with { EntrypointSha256 = Orchard.Profile.EntrypointSha256 });
    }

    private static void RejectApproval(AppSurfaceKeycloakBrandedProfile profile)
    {
        var execution = new AppSurfaceKeycloakSupervisedOptions();
        var error = Assert.Throws<AppSurfaceKeycloakException>(() => Harbor.Bind(execution: execution, approval: profile));
        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidThemeConfiguration, error.Code);
        Assert.DoesNotContain("sensitive", error.ToString());
        Assert.Null(execution.BrandedImage);
        Assert.Equal(AppSurfaceKeycloakSupervisedOptions.QualifiedKeycloakImage, execution.KeycloakImage);
    }

    [Fact]
    public async Task RejectsPublicRepairFromSyntheticSourceAgainstPinnedProductionInput()
    {
        using var temp = new TempDirectory();
        var source = WriteApi("1.62.0", "internal/ConfigUtil.class", "internal/InstrumentationUtil.class");
        var pristine = WriteApi("1.67.0", "trace/propagation/W3CTraceContextPropagator.class");
        var output = TestPathUtils.PathUnder(temp.Path, "repaired.jar");
        var repair = await OpenTelemetryApiRepair.CreateAsync(source, pristine, output);
        var options = new AppSurfaceKeycloakOptions { SupervisedExecution = new(), RequireIdentitySeed = true };

        var error = Assert.Throws<AppSurfaceKeycloakException>(() => Harbor.Configure(options, repair: repair));

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidThemeConfiguration, error.Code);
        Assert.Null(options.SupervisedExecution!.BrandedImage);
        Assert.Equal(AppSurfaceKeycloakSupervisedOptions.QualifiedKeycloakImage, options.SupervisedExecution.KeycloakImage);

        (string Path, string Sha256) WriteApi(string version, params string[] classes)
        {
            var path = TestPathUtils.PathUnder(temp.Path, version + ".jar");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                using (var manifest = archive.CreateEntry("META-INF/MANIFEST.MF").Open())
                    manifest.Write(Encoding.UTF8.GetBytes($"Manifest-Version: 1.0\r\nImplementation-Version: {version}\r\n\r\n"));
                foreach (var name in classes)
                {
                    using var entry = archive.CreateEntry("io/opentelemetry/api/" + name).Open();
                    entry.Write(Encoding.UTF8.GetBytes(name));
                }
            }
            return (path, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))));
        }
    }

    [Fact]
    public void HarborUsesSourceBoundControlledRepairAndLoginRegistrationThroughStoppedInventory()
    {
        var options = new AppSurfaceKeycloakOptions { SupervisedExecution = new(), RequireIdentitySeed = true };
        Harbor.Configure(options, repair: BrandedFixture.SourceBoundRepair);
        var snapshot = options.CreateRegistrationSnapshot();
        Assert.Equal("harbor", snapshot.Theme!.Manifest.ThemeName);
        Assert.Equal(Harbor.Reference.Value, snapshot.Options.SupervisedExecution!.KeycloakImage);
        var image = snapshot.Options.SupervisedExecution.BrandedImage!;
        Assert.Equal(Harbor.Manifest, image.ManifestDigest);
        Assert.Equal(3, image.Environment.Count);
        Assert.Equal("https://legal.harbor.example/privacy/", image.Environment["HARBOR_PRIVACY_URL"]);
        Assert.Equal("https://legal.harbor.example/terms/", image.Environment["HARBOR_TERMS_URL"]);
        Assert.Equal("https://desk.harbor.example/support/", image.Environment["HARBOR_SUPPORT_URL"]);

        var intent = BrandedServer(image);
        var profile = new SupervisedKeycloakContainerProfile(intent);
        var json = InspectServer(intent, image);
        Assert.Contains("/opt/keycloak/bin/harbor-entrypoint.sh", json);
        var observed = SupervisedDockerInspectDecoder.ContainerInventory(json, intent.Name, "id", "owner");
        observed.State.RequireStoppedState();
        Assert.True(profile.Matches(observed.Profile));
        Assert.False(profile.Matches(observed.Profile with { BrandedLaunchDigest = Orchard.Bind().ExpectedLaunchDigest }));
        Assert.Throws<InvalidOperationException>(() => profile.CreateArguments("owner", false, [], image.Environment));
        Assert.Throws<InvalidOperationException>(() => profile.CreateArguments("owner", false, [], Orchard.Bind().Environment, image));
    }

    [Theory]
    [InlineData("stale-checksums")]
    [InlineData("modified-catalog")]
    [InlineData("unreviewed-json")]
    [InlineData("stock")]
    public void OnlyTheReviewedBrandedCatalogAndMatchingChecksumsAreEligible(string fault)
    {
        using var temp = new TempDirectory();
        var options = new AppSurfaceKeycloakOptions { SupervisedExecution = new(), RequireIdentitySeed = true };
        Harbor.Configure(options);
        var login = options.LoginTheme!;
        var manifest = options.CreateRegistrationSnapshot().Theme!.Manifest;
        Assert.Contains(manifest.Files, file => file.RelativePath == "login/resources/img/assets.json");
        if (fault == "stale-checksums")
            Harbor.Bind(fault, execution: options.SupervisedExecution);
        else if (fault == "stock")
            options.SupervisedExecution = new() { KeycloakImage = Harbor.Reference.Value };
        else
        {
            CopyTheme(manifest, login, temp.Path);
            var name = fault == "modified-catalog" ? "assets.json" : "extra.json";
            File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "login", "resources", "img", name), "{}");
        }

        var error = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);
        Assert.Equal(fault is "stock" or "unreviewed-json"
            ? AppSurfaceKeycloakDiagnosticCodes.ThemeSourceInvalid
            : AppSurfaceKeycloakDiagnosticCodes.InvalidThemeConfiguration, error.Code);
    }

    private static void CopyTheme(AppSurfaceKeycloakThemeManifest manifest, AppSurfaceKeycloakThemeOptions login, string destination)
    {
        foreach (var entry in manifest.Files)
        {
            var path = TestPathUtils.PathUnder(destination, entry.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(TestPathUtils.PathUnder(login.SourceDirectory, entry.RelativePath), path);
        }
        login.SourceDirectory = destination;
    }

    [Theory]
    [InlineData("theme")]
    [InlineData("renamed")]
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
        if (fault == "renamed") login.Name = "harbor";
        if (fault == "repository")
        {
            var other = AppSurfaceKeycloakImageReference.Parse("registry.example/other:26.8.4@" + Orchard.Manifest);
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
            CopyTheme(AppSurfaceKeycloakThemeManifest.Create(login.Name, login.SourceDirectory), login, temp.Path);
            File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "login",
                fault == "changed-file" ? "footer.ftl" : "extra.css"), "drift");
        }
        var error = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);
        if (fault == "theme") Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, error.Code);
    }

    [Fact]
    public void BrandedThemeRequiresExactlyTheReviewedBaselineMember()
    {
        var options = new AppSurfaceKeycloakOptions { SupervisedExecution = new(), RequireIdentitySeed = true };
        Orchard.Configure(options);
        var login = options.LoginTheme!;
        var image = options.SupervisedExecution.BrandedImage!;
        var manifest = AppSurfaceKeycloakThemeManifest.Create(login.Name, login.SourceDirectory);
        var baseline = AppSurfaceKeycloakThemeManifest.CreateTemplateBaseline(login.Name, login.TemplateBaselineDirectory!);
        var member = Assert.Single(baseline.Files);
        image.ValidateTheme(Orchard.Reference, manifest, baseline);

        var renamed = member with { RelativePath = Harbor.Profile.TemplatePath };
        Reject(null);
        Reject(baseline with { Files = null! });
        Reject(baseline with { Files = [] });
        Reject(baseline with { Files = [member, renamed] });
        Reject(baseline with { Files = [renamed] });

        void Reject(AppSurfaceKeycloakThemeManifest? candidate)
        {
            var error = Assert.Throws<AppSurfaceKeycloakException>(() => image.ValidateTheme(Orchard.Reference, manifest, candidate));
            Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidThemeConfiguration, error.Code);
        }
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
        var approved = Orchard.Bind(existing: ReviewVolume("daemon", identity));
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
        var review = ReviewVolume("daemon", identity);
        var unnamed = Orchard.Bind(existing: review with { Name = null! });
        RejectVolume(() => unnamed.VerifyVolume("daemon", null));
        RejectVolume(() => unnamed.VerifyVolume("daemon", volume with { Name = null! }));
        foreach (var incomplete in new[] { review with { Inode = 0 }, review with { BirthSeconds = 0 },
            review with { BirthNanoseconds = 1_000_000_000 } })
            RejectVolume(() => Orchard.Bind(existing: incomplete).VerifyVolume("daemon", volume));
        RejectVolume(() => Orchard.Bind(existing: review).VerifyVolumeRoot(identity with { Root = null! }));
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
        var image = Orchard.Bind(existing: ReviewVolume(daemon, identity));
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

    [Fact]
    public void ApprovedLaunchDigestCannotAuthorizeAWorkerOrAnotherServerImage()
    {
        var image = Harbor.Bind();
        var server = BrandedServer(image);
        Reject(server with { Role = WorkerRole, Server = false, HistoricalServerUser = false });
        Reject(server with { Image = Orchard.Manifest, ImageId = Orchard.Manifest });

        void Reject(OwnedContainer intent)
        {
            var profile = new SupervisedKeycloakContainerProfile(intent);
            Assert.Throws<InvalidOperationException>(() => profile.CreateArguments("owner", false, [], image.Environment, image));
        }
    }

    [Fact]
    public void PublicLinksCannotProveALaunchWithoutAWrapper()
    {
        var image = Harbor.Bind();
        var settings = image.Environment.Select(pair => pair.Key + "=" + pair.Value).ToArray();
        Assert.Equal(image.ExpectedLaunchDigest, SupervisedKeycloakBrandedImage.LaunchDigest([image.Entrypoint], settings));
        Assert.Null(SupervisedKeycloakBrandedImage.LaunchDigest(null!, settings));
        Assert.Null(SupervisedKeycloakBrandedImage.LaunchDigest([null], settings));
    }

    [Fact]
    public void RecoveryIgnoresUnrelatedImageDefaultsButRejectsAmbiguousPublicLinks()
    {
        var orchard = Orchard.Bind();
        var harbor = Harbor.Bind();
        foreach (var image in new[] { orchard, harbor })
        {
            var settings = image.Environment.Select(pair => pair.Key + "=" + pair.Value).Reverse();
            Assert.Equal(image.ExpectedLaunchDigest, SupervisedKeycloakBrandedImage.LaunchDigest(
                [image.Entrypoint], ["DOCS_SUPPORT_URL=https://docs.example/", .. settings, "KC_TERMS_URL=unused"]));
        }
        var ambiguous = orchard.Environment.Concat(harbor.Environment).Select(pair => pair.Key + "=" + pair.Value);
        Assert.Null(SupervisedKeycloakBrandedImage.LaunchDigest([orchard.Entrypoint], ambiguous));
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
    [InlineData("other-wrapper")]
    [InlineData("wrong-origin")]
    [InlineData("mixed-prefix")]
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
            case "wrong-origin": termsEntry.ReplaceWith("APPSURFACE_TERMS_URL=https://other.example/terms/"); break;
            case "mixed-prefix": termsEntry.ReplaceWith("HARBOR_TERMS_URL=https://orchard.example/terms/"); break;
            case "other-wrapper": entrypoint[0] = Harbor.Profile.EntrypointPath; break;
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
        if (change is "wrapper" or "extra-argument" or "missing" or "duplicate" or "malformed" or "null" or "mixed-prefix")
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
        new(ServerRole, "orchard", "id", image.ManifestDigest, image.ManifestDigest, "anchor", false, true, [], [])
        { HistoricalServerUser = true, BrandedLaunchDigest = image.ExpectedLaunchDigest };

    private static string InspectServer(OwnedContainer intent, SupervisedKeycloakBrandedImage image)
    {
        var args = new SupervisedKeycloakContainerProfile(intent).CreateArguments("owner", false, ["start-dev"], image.Environment, image);
        return SyntheticDockerCreateProjection.FromArguments("id", image.ManifestDigest, args).InspectJson("exited", 0, 0);
    }
}
