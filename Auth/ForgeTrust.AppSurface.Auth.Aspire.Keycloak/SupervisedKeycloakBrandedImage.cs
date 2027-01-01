using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakOwnership;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Binds an independently reviewed branded server to in-process security inspection.</summary>
/// <remarks>Only the local platform manifest may run. Repository identity is retained for theme comparison.
/// No serialized evidence, shell arguments, arbitrary environment keys or credential values are accepted.</remarks>
internal sealed class SupervisedKeycloakBrandedImage
{
    private const string KeycloakVersion = "26.8.4";
    private const string SourceIndex = "sha256:d6fa62cdbf02f731d58ecc23d26dc90d3696a7bd839d6452189ad19b454bb165";
    private const string SourceManifest = "sha256:9e492e285f1fc43166e7d57dc3c65dc0bb4ed91655e09277e6ba7b10be619824";
    private const string RuntimeIndex = "sha256:600e99e39da14b6a909027a924136c423e9334cb7347a8a77d5908bdaa3011b7";
    private const string SourceGuava = "b530942257fb935f8b2cfaa5f8eb5bd59c555fd8e8d01b8ce98912e077ea606c";
    private const string SourceMariaDb = "42604178b9e57ec08ee0035079961516f086e455d0141f0b22c6eff29fb2fff4";
    private const string SourceServices = "6cf642bb12cb6c6658e0b7701037ed1d773abca13dc1b98ec05124167ade8731";
    private const string SourceThemes = "bb174cbfa8e4a13af0987a18127547f3fd2c83adc6e39bb87f913987629a20ae";
    private const string SourceOtelApi = "d58143928c049233653e6bf1282ff8a767ebdd5e6a82b3f336158c30e40b431d";
    private const string SourceOtelCommon = "d6310bebde67d65c1519696728d8604005315ed08ab14071956fc0826fd71815";
    private const string SourceOtelContext = "8ec86c3609222b9b6307bf40154c1f1c288d1f18ada0155409e7797adbdbe517";
    private const string Privacy = "_PRIVACY_URL";
    private const string Terms = "_TERMS_URL";
    private const string Support = "_SUPPORT_URL";
    private const string ThemeChecksums = "/opt/keycloak/theme-manifest.sha256";
    private readonly AppSurfaceKeycloakBrandedImageReview _review;
    private readonly ImmutableArray<KeycloakThemeInput> _inputs;

    /// <summary>The only executable approved for the reviewed image. Docker receives it as one argument.</summary>
    internal string Entrypoint => _review.Profile.EntrypointPath;

    /// <summary>The inspected Linux ARM64 platform manifest, used directly by local Docker.</summary>
    internal string ManifestDigest => "sha256:" + _review.Image.Sha256;

    /// <summary>The three public links derived solely from independently reviewed origins.</summary>
    internal ImmutableDictionary<string, string> Environment { get; }

    /// <summary>Nonsecret marker projection used again during stopped inventory and guarded recovery.</summary>
    internal string ExpectedLaunchDigest { get; }

    /// <summary>Allows the specific asset catalog only when its destination and bytes were inspected.</summary>
    internal bool IncludesAssetCatalog { get; }

    private SupervisedKeycloakBrandedImage(AppSurfaceKeycloakBrandedImageReview review, KeycloakSecurityRecipe recipe)
    {
        _review = review;
        _inputs = recipe.ThemeInputs;
        var profile = review.Profile;
        var catalog = AppSurfaceKeycloakThemeRegistrationState.GetContainerDirectory(profile.ThemeName)
            + "/" + AppSurfaceKeycloakThemeManifest.AssetCatalogPath;
        IncludesAssetCatalog = _inputs.Any(input => input.DestinationPath == catalog);
        Environment = ImmutableDictionary<string, string>.Empty
            .Add(profile.SettingPrefix + Privacy, profile.LegalOrigin + "/privacy/")
            .Add(profile.SettingPrefix + Terms, profile.LegalOrigin + "/terms/")
            .Add(profile.SettingPrefix + Support, profile.SupportOrigin + "/support/");
        ExpectedLaunchDigest = LaunchDigest([Entrypoint], Environment.Select(pair => pair.Key + "=" + pair.Value))
            ?? throw Invalid();
    }

    /// <summary>Checks the inspected plan against the review and the in-process result of the bounded API repair.</summary>
    internal static SupervisedKeycloakBrandedImage Bind(AppSurfaceKeycloakBrandedImageReview review,
        CapturedKeycloakPlan plan, VerifiedKeycloakImageEvidence evidence, OpenTelemetryApiRepair repair)
    {
        if (review is not { Image: not null, Profile: { } profile } || !profile.IsValid()
            || plan is null || evidence is null || repair is null
            || review.Image.Tag != KeycloakVersion
            || plan.Digest != review.PlanDigest || evidence.Image.ManifestDigest != "sha256:" + review.Image.Sha256)
            throw Invalid();

        VerifyInspection(plan, evidence);
        VerifyRecipe(plan.Recipe, evidence, profile);
        VerifyJava(plan.Recipe, evidence, repair);
        return new(review, plan.Recipe);
    }

    private static void VerifyInspection(CapturedKeycloakPlan plan, VerifiedKeycloakImageEvidence evidence)
    {
        if (evidence.PlanDigest != plan.Digest || evidence.RecipeDigest != plan.RecipeDigest
            || evidence.PolicyDigest != plan.PolicyDigest || plan.Mode != KeycloakRecipeMode.Security
            || evidence.Mode != plan.Mode || plan.Platform != "linux/arm64" || evidence.Image.Platform != plan.Platform)
            throw Invalid();
    }

    private static void VerifyRecipe(KeycloakSecurityRecipe recipe, VerifiedKeycloakImageEvidence evidence,
        AppSurfaceKeycloakBrandedProfile profile)
    {
        var runtimes = recipe.Operations.OfType<KeycloakOperation.RuntimeProfileOperation>().ToArray();
        var sources = evidence.InputImages.Where(input => input.Role == "source").ToArray();
        if (recipe.KeycloakVersion != KeycloakVersion || recipe.SourceImage.Index != SourceIndex
            || recipe.SourceImage.PlatformManifest != SourceManifest || recipe.SourceImage.Platform != "linux/arm64"
            || sources is not [var source] || source.IndexDigest != SourceIndex
            || source.ManifestDigest != SourceManifest || source.Platform != "linux/arm64"
            || recipe.Operations.Length != 2
            || runtimes is not [var runtime]
            || runtime.Profile is not { TemplateName: "corretto-alpine", Version: "1" }
            || runtime.Profile.RuntimeOciIdentities is not [{ Platform: "linux/arm64", Digest: RuntimeIndex }]
            || recipe.EntrypointPath != profile.EntrypointPath
            || recipe.TemplateBaseline is not { } baseline
            || baseline.ArchivePath != "/opt/keycloak/lib/lib/main/org.keycloak.keycloak-themes-26.8.4.jar"
            || baseline.ArchiveSha256 != SourceThemes || baseline.Entry != "theme/base/" + profile.TemplatePath
            || baseline.Sha256 != profile.TemplateSha256 || baseline.Sha256 != evidence.TemplateBaselineSha256)
            throw Invalid();

        VerifyCheck(evidence, runtime.Id, "runtime:immutable-handoff", evidence.Image.ManifestDigest);
        VerifyCheck(evidence, runtime.Id, "runtime:config", evidence.Image.ConfigDigest);
        VerifyCheck(evidence, runtime.Id, "runtime:platform", evidence.Image.Platform);
        VerifyCheck(evidence, "template-baseline", "template:reviewed-upstream-baseline", baseline.Sha256);
        VerifySourceJar(evidence, "org.keycloak.keycloak-themes-26.8.4.jar", SourceThemes);
        VerifySourceJar(evidence, "org.keycloak.keycloak-services-26.8.4.jar", SourceServices);

        // Capture guarantees unique destinations. Exclude additional launchers and unrelated theme trees.
        var prefix = AppSurfaceKeycloakThemeRegistrationState.GetContainerDirectory(profile.ThemeName) + "/";
        if (!recipe.ThemeInputs.Any(input => input.DestinationPath == profile.EntrypointPath
                && input.Sha256 == profile.EntrypointSha256)
            || !recipe.ThemeInputs.Any(input => input.DestinationPath == prefix + profile.TemplatePath))
            throw Invalid();

        foreach (var input in recipe.ThemeInputs)
        {
            if (input.DestinationPath is not { } path || (path != profile.EntrypointPath && path != ThemeChecksums
                && !path.StartsWith(prefix + "login/", StringComparison.Ordinal)))
                throw Invalid();
            VerifyFile(evidence, input.Id, path, input.Sha256);
        }
    }

    private static void VerifyFile(VerifiedKeycloakImageEvidence evidence, string owner, string path, string sha256) =>
        VerifyCheck(evidence, owner, "file:" + path.TrimStart('/'), "sha256:" + sha256);

    private static void VerifyCheck(VerifiedKeycloakImageEvidence evidence, string owner, string id, string expected)
    {
        if (evidence.Checks.Where(check => check.Id == id).ToArray() is not [var check]
            || check.OperationId != owner || check.Expected != expected || check.Observed != expected)
            throw Invalid();
    }

    private static void VerifyJava(KeycloakSecurityRecipe recipe, VerifiedKeycloakImageEvidence evidence,
        OpenTelemetryApiRepair repair)
    {
        // Capture validates original files and enforces unique destinations and a closed membership per group.
        var groups = recipe.Operations.OfType<KeycloakOperation.ArtifactReplacementGroupOperation>().ToArray();
        if (groups.Length != 1) throw Invalid();
        var otel = groups[0];
        if (otel.Id != "otel" || otel.Group.Id != "otel"
            || otel.Group.Replacements.Length != 3
            || !otel.Group.Replacements.Select(item => item.Replacement.Coordinate).SequenceEqual([
                new ArtifactCoordinate("io.opentelemetry", "opentelemetry-api", "1.67.0", null, "jar"),
                new ArtifactCoordinate("io.opentelemetry", "opentelemetry-common", "1.67.0", null, "jar"),
                new ArtifactCoordinate("io.opentelemetry", "opentelemetry-context", "1.67.0", null, "jar")]))
            throw Invalid();

        var api = RequireJar("io.opentelemetry", "opentelemetry-api", "1.62.0", "1.67.0");
        var common = RequireJar("io.opentelemetry", "opentelemetry-common", "1.62.0", "1.67.0");
        var context = RequireJar("io.opentelemetry", "opentelemetry-context", "1.62.0", "1.67.0");
        if (api.Original.Sha256 != SourceOtelApi
            || common.Original.Sha256 != SourceOtelCommon
            || context.Original.Sha256 != SourceOtelContext
            || repair.OriginalSha256 == repair.PristineSha256 || repair.DerivedSha256 == repair.PristineSha256
            || repair.DerivedSha256 == repair.OriginalSha256
            || api.Original.Sha256 != repair.OriginalSha256 || api.Replacement.Sha256 != repair.DerivedSha256
            || !recipe.MaterialReferences.Any(m => m.Sha256 == repair.PristineSha256)
            || !recipe.MaterialReferences.Any(m => m.Sha256 == repair.DerivedSha256 && m.CapturedHostInput
                && string.IsNullOrEmpty(m.ExactHttpsUri) && recipe.CapturedHostInputs.Contains(m.Id)))
            throw Invalid();

        // These artifacts are already present at the exact 26.8.4 Quarkus BOM versions.
        // Their source bytes must survive unchanged through the single OTel replacement group.
        VerifySourceJar(evidence, "com.google.guava.guava-33.7.2-jre.jar", SourceGuava);
        VerifySourceJar(evidence, "org.mariadb.jdbc.mariadb-java-client-3.5.11.jar", SourceMariaDb);

        ArtifactReplacement RequireJar(
            string group, string artifact, string original, string replacement)
        {
            var path = $"/opt/keycloak/lib/lib/main/{group}.{artifact}-{original}.jar";
            var coordinate = new ArtifactCoordinate(group, artifact, original, null, "jar");
            var jars = otel.Group.Replacements.Where(item => item.Original.Coordinate == coordinate
                && item.Original.Destination == path
                && item.Replacement.Coordinate == coordinate with { Version = replacement }
                && item.Replacement.Destination == path).ToArray();
            if (jars is not [var jar]) throw Invalid();
            VerifyFile(evidence, otel.Id, path, jar.Replacement.Sha256);
            return jar;
        }
    }

    private static void VerifySourceJar(VerifiedKeycloakImageEvidence evidence, string fileName, string sha256) =>
        VerifyFile(evidence, "source", "/opt/keycloak/lib/lib/main/" + fileName, sha256);

    /// <summary>Checks the exact mounted theme and the single reviewed upstream member before live iteration.</summary>
    internal void ValidateTheme(AppSurfaceKeycloakImageReference image, AppSurfaceKeycloakThemeManifest manifest,
        AppSurfaceKeycloakThemeManifest? baseline)
    {
        var profile = _review.Profile;
        if (image.RepositoryDigest != _review.Image.RepositoryDigest || manifest.ThemeName != profile.ThemeName
            || baseline?.Files is not [var member] || member.RelativePath != profile.TemplatePath
            || member.Sha256 != profile.TemplateSha256)
            throw Invalid();

        var prefix = AppSurfaceKeycloakThemeRegistrationState.GetContainerDirectory(manifest.ThemeName) + "/";
        if (_inputs.Count(input => input.DestinationPath!.StartsWith(prefix, StringComparison.Ordinal)) != manifest.Files.Count
            || manifest.Files.Any(file => !_inputs.Any(input =>
                input.DestinationPath == prefix + file.RelativePath && input.Sha256 == file.Sha256)))
            throw Invalid();

        // Optional image metadata lives outside the mount. Bind its exact bytes to the complete sorted tree.
        if (_inputs.FirstOrDefault(input => input.DestinationPath == ThemeChecksums) is { } checksums)
        {
            var lines = string.Concat(manifest.Files.Select(file =>
                $"{file.Sha256}  {manifest.ThemeName}/{file.RelativePath}\n"));
            if (checksums.Sha256 != Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lines))))
                throw Invalid();
        }
    }

    /// <summary>Rejects a changed Docker image ID at both preflight and recorded server creation.</summary>
    internal void VerifyLocalId(string imageId)
    {
        if (imageId != ManifestDigest) throw Invalid();
    }

    /// <summary>Projects only the expected wrapper and unique public values from Docker inspection into a marker digest.</summary>
    /// <remarks>Docker merges image defaults into the environment. Require exactly one complete, unambiguous
    /// namespace. The ordered assignments include the prefix and must match the reviewed launch digest.</remarks>
    internal static string? LaunchDigest(string?[] entrypoint, IEnumerable<string?> environment)
    {
        if (entrypoint is not [string wrapper] || !AppSurfaceKeycloakBrandedProfile.IsWrapper(wrapper)) return null;
        var groups = new Dictionary<string, Dictionary<string, string?>>(StringComparer.Ordinal);
        foreach (var value in environment)
        {
            if (value is null) return null;
            var separator = value.IndexOf('=');
            var key = separator < 0 ? value : value[..separator];
            var split = key.IndexOf('_');
            if (split < 0 || key[split..] is not (Privacy or Terms or Support)) continue;
            var prefix = key[..split];
            if (!AppSurfaceKeycloakBrandedProfile.IsSettingPrefix(prefix)) continue;
            if (!groups.TryGetValue(prefix, out var group))
            {
                group = new(StringComparer.Ordinal);
                groups.Add(prefix, group);
            }
            var suffix = key[split..];
            if (separator < 0 || !group.TryAdd(suffix, value)) group[suffix] = null;
        }
        if (groups.Values.Where(group => group.Count == 3).ToArray() is not [var links]
            || links.ContainsValue(null)) return null;
        // Preserve the schema-4 byte order for existing Orchard markers regardless of Docker environment order.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { wrapper, links[Privacy], links[Terms], links[Support] });
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>Refuses any unapproved existing volume or missing approved volume before creation or reservation.</summary>
    /// <remarks>Only a fresh or disposable run may omit both the review and the Docker observation.</remarks>
    internal void VerifyVolume(string daemonId, SupervisedVolume? existing)
    {
        if (_review.ExistingVolume is null && existing is null) return;
        if (existing is null || _review.ExistingVolume is not { } review)
            throw Invalid();

        var expected = review.Identity;
        if (review.Inode == 0 || review.BirthSeconds <= 0 || review.BirthNanoseconds >= 1_000_000_000
            || string.IsNullOrWhiteSpace(review.DaemonId) || !SupervisedDocker.IsSupportedVolumeName(expected.Name)
            || string.IsNullOrWhiteSpace(expected.CreatedAt) || expected.Mountpoint is not ['/', ..])
            throw Invalid();

        var approved = new SupervisedVolume(expected.Name, "local", "local", expected.CreatedAt, expected.Mountpoint);
        if (review.DaemonId != daemonId || existing != approved)
            throw Invalid();
    }

    /// <summary>Checks the read-only worker's physical root observation before exposing any reviewed data to a server.</summary>
    internal void VerifyVolumeRoot(VolumeIdentity? actual)
    {
        if (_review.ExistingVolume is { } review && review.Identity != actual) throw Invalid();
    }

    private static AppSurfaceKeycloakException Invalid() => new(AppSurfaceKeycloakDiagnosticCodes.InvalidThemeConfiguration,
        "The branded server does not match its reviewed plan, image, theme, public origins or test volume. Recheck the branded image handoff.");
}
