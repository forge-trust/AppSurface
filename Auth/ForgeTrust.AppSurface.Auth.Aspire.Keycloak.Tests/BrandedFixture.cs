using System.Collections.Immutable;
using System.Security.Cryptography;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakOwnership;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

/// <summary>Test-only handoff with real fixture file hashes and explicitly synthetic plan and image identities.</summary>
internal sealed class BrandedFixture
{
    internal static readonly BrandedFixture Orchard = new('b', new(
        "/opt/keycloak/bin/appsurface-entrypoint.sh", "31a2dbb4efe0a79b291c9ec3edb4be889686bfe51361a19aad7ca512673dcd6d",
        "APPSURFACE", "https://orchard.example", "https://help.orchard.example",
        "orchard", "login/footer.ftl", "3e81a9f78b2c15268b29e1f3a18ada54304c0d46fc7337bf966fdcb30a9b862e"));

    internal static readonly BrandedFixture Harbor = new('f', new(
        "/opt/keycloak/bin/harbor-entrypoint.sh", "c8090049cddb1233438e81051131f7c59897a04a2c1c183d3bc93e980055022b",
        "HARBOR", "https://legal.harbor.example", "https://desk.harbor.example",
        "harbor", "login/login.ftl", "ac0bdaa0d337ac803434ec5c44e7f3769a4d2ed267ae347a2486d168dd5b9b2e"));

    private static readonly string Other = new('c', 64);
    private const string Platform = "linux/arm64";
    private const string SourceIndex = "sha256:d6fa62cdbf02f731d58ecc23d26dc90d3696a7bd839d6452189ad19b454bb165";
    private const string SourceManifest = "sha256:9e492e285f1fc43166e7d57dc3c65dc0bb4ed91655e09277e6ba7b10be619824";
    private const string SourceOtelApi = "d58143928c049233653e6bf1282ff8a767ebdd5e6a82b3f336158c30e40b431d";
    private const string PristineOtelApi = "538d1dff2f9a37aecbc0ef98fd17273a3affb058e734e6763a3a07a38a5fdc59";
    private const string DerivedOtelApi = "63ed84f01216acc261394b03acd30b66ebf23dd612712bf14bcc9cc6e484b7db";
    internal static OpenTelemetryApiRepair SourceBoundRepair => new(SourceOtelApi, PristineOtelApi, DerivedOtelApi);
    private readonly string _root;
    internal string Manifest { get; }
    internal AppSurfaceKeycloakBrandedProfile Profile { get; }
    internal AppSurfaceKeycloakImageReference Reference { get; }
    internal string Theme => TestPathUtils.PathUnder(_root, "theme");

    private BrandedFixture(char digest, AppSurfaceKeycloakBrandedProfile profile)
    {
        Profile = profile;
        Manifest = "sha256:" + new string(digest, 64);
        Reference = AppSurfaceKeycloakImageReference.Parse($"registry.example/{profile.ThemeName}:26.8.4@{Manifest}");
        var root = TestPathUtils.PathUnder(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory),
            "tests", "keycloak-identity-feasibility", "branded-image");
        _root = profile.ThemeName == "orchard" ? root : TestPathUtils.PathUnder(root, profile.ThemeName);
    }

    internal static AppSurfaceKeycloakBrandedVolumeReview ReviewVolume(string daemon, VolumeIdentity volume) =>
        new(daemon, volume.Name, volume.CreatedAt, volume.Mountpoint, volume.Root.DeviceMajor,
            volume.Root.DeviceMinor, volume.Root.Inode, volume.Root.BirthSeconds, volume.Root.BirthNanoseconds);

    internal void Configure(AppSurfaceKeycloakOptions options, AppSurfaceKeycloakBrandedVolumeReview? existing = null,
        OpenTelemetryApiRepair? repair = null)
    {
        Bind(existing: existing, execution: options.SupervisedExecution!, repair: repair);
        options.LoginTheme = new(Profile.ThemeName, Theme, Reference)
        {
            Platform = Platform,
            TemplateBaselineDirectory = TestPathUtils.PathUnder(_root, "baseline")
        };
    }

    internal SupervisedKeycloakBrandedImage Bind(string? fault = null, AppSurfaceKeycloakBrandedVolumeReview? existing = null,
        AppSurfaceKeycloakSupervisedOptions? execution = null, OpenTelemetryApiRepair? repair = null,
        AppSurfaceKeycloakBrandedProfile? approval = null)
    {
        var planDigest = new string('a', 64);
        var reviewed = approval ?? Profile with
        {
            LegalOrigin = fault switch
            {
                "secret" => "https://sensitive@orchard.example",
                "http" => "http://orchard.example",
                "query" => "https://orchard.example/?sensitive",
                "fragment" => "https://orchard.example#sensitive",
                "path" => "https://orchard.example/extra",
                _ => Profile.LegalOrigin
            },
            SupportOrigin = fault == "missing-origin" ? "" : Profile.SupportOrigin,
            TemplateSha256 = fault == "stale-pin" ? Other : Profile.TemplateSha256
        };
        var image = fault == "retired-tag"
            ? AppSurfaceKeycloakImageReference.Parse($"registry.example/{Profile.ThemeName}:26.8.2@{Manifest}")
            : Reference;
        var review = new AppSurfaceKeycloakBrandedImageReview(fault == "approval" ? Other : planDigest,
            fault == "null-image" ? null! : image, fault == "null-profile" ? null! : reviewed, existing);
        repair ??= new OpenTelemetryApiRepair(SourceOtelApi,
            fault == "alias-original" ? SourceOtelApi : PristineOtelApi,
            fault == "alias-derived" ? SourceOtelApi : fault == "alias-pristine" ? PristineOtelApi : DerivedOtelApi);
        var recipe = Recipe(fault, repair);
        var snapshot = new SnapshotHandle(_root, planDigest, [], new string('d', 64), new string('e', 64));
        using var plan = new CapturedKeycloakPlan(snapshot, recipe,
            KeycloakMaterialTrustPolicy.Create("fixture", "fixture", [], [], [], [], [], [], [], []));
        var evidence = Inspect(plan, fault, repair);
        if (fault == "wrong-repair-source")
            repair = new(Other, repair.PristineSha256, repair.DerivedSha256);
        execution ??= new();
        Assert.Same(execution, execution.UseBrandedImage(
            fault == "null-review" ? null! : review,
            fault == "null-plan" ? null! : plan,
            fault == "null-evidence" ? null! : evidence,
            fault == "null-repair" ? null! : repair));
        return Assert.IsType<SupervisedKeycloakBrandedImage>(execution.BrandedImage);
    }

    private KeycloakSecurityRecipe Recipe(string? fault, OpenTelemetryApiRepair repair)
    {
        var source = new KeycloakImageIdentity(fault == "source" ? Manifest : SourceIndex,
            fault == "source-manifest" ? Manifest : SourceManifest, Platform);
        var runtime = new OciIdentity("docker.io/library/amazoncorretto:21-alpine", fault == "runtime" ? Manifest :
            "sha256:600e99e39da14b6a909027a924136c423e9334cb7347a8a77d5908bdaa3011b7")
        {
            Id = fault == "duplicate-source" ? "source" : "runtime",
            Platform = fault == "wrong-runtime-platform" ? "linux/amd64" : Platform
        };
        var profile = RuntimeProfile.Create("runtime", fault == "runtime-version" ? "2" : "1",
            fault == "runtime-template" ? "other" : "corretto-alpine", ["keycloak-26.8.4"]) with
        {
            RuntimeOciIdentities = fault == "extra-runtime" ? [runtime, runtime] : [runtime]
        };
        var inputs = AppSurfaceKeycloakThemeManifest.Create(Profile.ThemeName, Theme, includeAssetCatalog: true).Files.Select(file =>
            new KeycloakThemeInput(file.RelativePath, file.Sha256, null, null)
            { DestinationPath = "/opt/keycloak/themes/" + Profile.ThemeName + "/" + file.RelativePath }).ToList();
        if (Profile.ThemeName == "harbor")
            inputs.Add(new("theme-checksums", fault == "stale-checksums" ? Other : Hash("theme-manifest.sha256"), null, null)
            { DestinationPath = "/opt/keycloak/theme-manifest.sha256" });
        if (fault != "missing-wrapper")
            inputs.Add(new("wrapper", fault == "changed-wrapper" ? Other : Hash("entrypoint.sh"), null, null) { DestinationPath = Profile.EntrypointPath });
        if (fault == "missing-path") inputs.Add(new("unmapped-asset", Other, null, null));
        if (fault == "extra-bin") inputs.Add(new("extra", Other, null, null) { DestinationPath = "/opt/keycloak/bin/kc.sh" });
        if (fault == "extra-metadata") inputs.Add(new("extra", Other, null, null) { DestinationPath = "/opt/keycloak/theme-manifest.json" });
        if (fault == "unrelated-theme") inputs.Add(new("extra", Other, null, null) { DestinationPath = "/opt/keycloak/themes/other/login/style.css" });
        if (fault == "missing-template") inputs.RemoveAll(input => input.Id == Profile.TemplatePath);
        var operations = Java(fault, repair).ToList();
        if (fault != "missing-runtime") operations.Add(new KeycloakOperation.RuntimeProfileOperation(profile));
        if (fault == "extra-profile") operations.Add(new KeycloakOperation.RuntimeProfileOperation(profile));
        return KeycloakSecurityRecipe.Create(1, source, [], operations,
            KeycloakRecipeMode.Security, inputs, fault == "missing-binding" ? [] : ["derived"]) with
        {
            MaterialReferences = [
                new("pristine", "https://example.org/api.jar", fault == "pristine-api" ? Other : repair.PristineSha256, 8192),
                new("derived", fault == "derived-url" ? "https://example.org/api.jar" : "", fault == "unbound-derived" ? Other : repair.DerivedSha256, 8192)
                    { CapturedHostInput = fault != "remote-derived" }
            ],
            KeycloakVersion = fault == "version" ? "26.8.2" : "26.8.4",
            EntrypointPath = fault == "wrapper" ? "/bin/sh" : Profile.EntrypointPath,
            TemplateBaseline = fault == "absent-baseline" ? null : new(
                fault == "baseline-path" ? "/opt/keycloak/lib/lib/main/other.jar" : "/opt/keycloak/lib/lib/main/org.keycloak.keycloak-themes-26.8.4.jar",
                fault == "baseline-archive" ? Other : "bb174cbfa8e4a13af0987a18127547f3fd2c83adc6e39bb87f913987629a20ae",
                fault == "baseline" ? "theme/base/login/login.ftl" : "theme/base/" + Profile.TemplatePath,
                Hash("baseline/" + Profile.TemplatePath), "baseline")
        };
    }

    private VerifiedKeycloakImageEvidence Inspect(CapturedKeycloakPlan plan, string? fault, OpenTelemetryApiRepair repair)
    {
        var recipe = plan.Recipe;
        var image = new KeycloakInspectionImage(fault == "image" ? "sha256:" + Other : Manifest, "sha256:" + Other,
            fault == "platform" ? "linux/amd64" : Platform, [Manifest]);
        var checks = recipe.ThemeInputs.Where(input => input.DestinationPath is not null && (fault != "missing-check" || input.Id != "wrapper")).Select(input =>
            new KeycloakObservedCheck("file:" + input.DestinationPath!.TrimStart('/'), "sha256:" + input.Sha256,
                "sha256:" + (fault == "changed-check" ? Other : input.Sha256))).ToList();
        foreach (var jar in recipe.Operations.OfType<KeycloakOperation.ArtifactReplacementGroupOperation>()
            .SelectMany(operation => operation.Group.Replacements).Select(item => item.Replacement)
            .Where(jar => fault != "missing-observation" || jar.Sha256 != repair.DerivedSha256))
        {
            checks.Add(new("file:" + jar.Destination.TrimStart('/'), "sha256:" + jar.Sha256, "sha256:" + jar.Sha256));
        }
        foreach (var (id, fileName, sha256) in SourceJars())
        {
            if (fault == "missing-source-" + id) continue;
            var observed = fault == "changed-source-" + id ? Other : sha256;
            checks.Add(new("file:opt/keycloak/lib/lib/main/" + fileName, "sha256:" + sha256, "sha256:" + observed));
        }
        // A malformed plan with two runtime owners cannot attribute runtime checks to a single operation.
        if (fault != "extra-profile")
        {
            checks.Add(new("runtime:immutable-handoff", image.ManifestDigest, fault == "runtime-handoff" ? Other : image.ManifestDigest));
            checks.Add(new("runtime:config", fault == "wrong-expected-config" ? Manifest : image.ConfigDigest,
                fault == "runtime-config" ? Other : image.ConfigDigest));
            checks.Add(new("runtime:platform", Platform, fault == "runtime-platform" ? "linux/amd64" : Platform));
        }
        if (fault != "missing-baseline-check" && recipe.TemplateBaseline is { } baseline)
            checks.Add(new("template:reviewed-upstream-baseline", baseline.Sha256,
                fault == "stale-baseline-check" ? Other : baseline.Sha256));
        if (fault == "duplicate-check") checks.Add(checks[0]);
        // Keep the synthetic plan digests stable to exercise the independent inspection comparisons.
        var observedRecipe = fault switch
        {
            "observed-index" => recipe with { SourceImage = recipe.SourceImage with { Index = Manifest } },
            "observed-manifest" => recipe with { SourceImage = recipe.SourceImage with { PlatformManifest = Manifest } },
            "observed-platform" => recipe with { SourceImage = recipe.SourceImage with { Platform = "linux/amd64" } },
            "observed-baseline" => recipe with { TemplateBaseline = recipe.TemplateBaseline! with { Sha256 = Other } },
            _ => recipe
        };
        using var observation = new CapturedKeycloakPlan(plan.Snapshot, observedRecipe, plan.Policy);
        return new VerifiedKeycloakImageEvidence(fault == "plan" ? Other : plan.Digest, image,
            fault == "theme-only" ? KeycloakRecipeMode.ThemeOnly : KeycloakRecipeMode.Security, checks, observation);
    }

    private static IEnumerable<KeycloakOperation> Java(string? fault, OpenTelemetryApiRepair repair)
    {
        ArtifactReplacement Jar(string group, string artifact, string from, string to, char digest)
        {
            var path = $"/opt/keycloak/lib/lib/main/{group}.{artifact}-{from}.jar";
            var api = artifact == "opentelemetry-api";
            var originalHash = artifact switch
            {
                "opentelemetry-api" => repair.OriginalSha256,
                "opentelemetry-common" => "d6310bebde67d65c1519696728d8604005315ed08ab14071956fc0826fd71815",
                "opentelemetry-context" => "8ec86c3609222b9b6307bf40154c1f1c288d1f18ada0155409e7797adbdbe517",
                _ => new string('a', 64)
            };
            if (api && fault == "original-api"
                || fault == "changed-original-common" && artifact == "opentelemetry-common"
                || fault == "changed-original-context" && artifact == "opentelemetry-context")
                originalHash = Other;
            return new(new(new(group, artifact, from, null, "jar"), originalHash, "", path),
                new(new(group, api && fault == "changed-coordinate" ? "other" : artifact, to, null, "jar"),
                    api && fault != "derived-api" ? repair.DerivedSha256 : new string(digest, 64), "", path));
        }

        static KeycloakOperation Group(string name, params ArtifactReplacement[] jars) =>
            new KeycloakOperation.ArtifactReplacementGroupOperation(
                ArtifactReplacementGroup.Create(name, jars, jars.Select(jar => jar.Replacement.Coordinate)));
        var api = Jar("io.opentelemetry", "opentelemetry-api", "1.62.0", "1.67.0", '6');
        var common = Jar("io.opentelemetry", fault == "missing-common" ? "other" : "opentelemetry-common", "1.62.0", "1.67.0", '7');
        var context = Jar("io.opentelemetry", "opentelemetry-context", "1.62.0", fault == "old-context" ? "1.63.0" : "1.67.0", '8');
        if (fault == "archive-instead-of-group")
        {
            var modules = ImmutableDictionary<string, string>.Empty;
            yield return new KeycloakOperation.EmbeddedArchiveReplacementOperation(
                new("otel", "1", "embedded", api.Original.Coordinate, api.Replacement.Coordinate, [], [], [])
                {
                    ModuleSet = new(api.Original, api.Replacement, api.Original.Destination, modules, modules)
                });
            yield break;
        }
        if (fault == "split-common")
        {
            yield return Group("otel-api", api);
            yield return Group("otel-rest", common, context);
            yield break;
        }
        if (fault == "split-context")
        {
            yield return Group("otel-api", api, common);
            yield return Group("otel-context", context);
            yield break;
        }
        if (fault == "extra-jar") yield return Group("extra", Jar("other", "other", "1", "2", '9'));
        if (fault != "missing-group")
            yield return fault switch
            {
                "extra-otel-member" => Group("otel", api, common, context, Jar("io.opentelemetry", "opentelemetry-sdk", "1.62.0", "1.67.0", '9')),
                "wrong-otel-order" => Group("otel", context, common, api),
                "wrong-operation-id" => Group("otel", api, common, context) with { Id = "other" },
                "wrong-group-id" => Group("other", api, common, context) with { Id = "otel" },
                _ => Group("otel", api, common, context)
            };
    }

    private static (string Id, string FileName, string Sha256)[] SourceJars() =>
    [
        ("guava", "com.google.guava.guava-33.7.2-jre.jar", "b530942257fb935f8b2cfaa5f8eb5bd59c555fd8e8d01b8ce98912e077ea606c"),
        ("mariadb", "org.mariadb.jdbc.mariadb-java-client-3.5.11.jar", "42604178b9e57ec08ee0035079961516f086e455d0141f0b22c6eff29fb2fff4"),
        ("services", "org.keycloak.keycloak-services-26.8.4.jar", "6cf642bb12cb6c6658e0b7701037ed1d773abca13dc1b98ec05124167ade8731"),
        ("themes", "org.keycloak.keycloak-themes-26.8.4.jar", "bb174cbfa8e4a13af0987a18127547f3fd2c83adc6e39bb87f913987629a20ae")
    ];

    private string Hash(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(TestPathUtils.PathUnder(_root, path))));
}
