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
    private const string SourceIndex = "sha256:7e66a96e4739239070aeaf72e4c5decf0f7f682cfc725b9f7ea2b336eaba38b3";
    private const string RuntimeIndex = "sha256:600e99e39da14b6a909027a924136c423e9334cb7347a8a77d5908bdaa3011b7";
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
        if (recipe.KeycloakVersion != "26.8.2" || recipe.SourceImage.Index != SourceIndex
            || runtimes is not [var runtime]
            || runtime.Profile is not { TemplateName: "corretto-alpine", Version: "1" }
            || runtime.Profile.RuntimeOciIdentities is not [{ Platform: "linux/arm64", Digest: RuntimeIndex }]
            || recipe.EntrypointPath != profile.EntrypointPath
            || recipe.TemplateBaseline is not { } baseline || baseline.Entry != "theme/base/" + profile.TemplatePath
            || baseline.Sha256 != profile.TemplateSha256 || baseline.Sha256 != evidence.TemplateBaselineSha256)
            throw Invalid();

        VerifyCheck(evidence, runtime.Id, "runtime:immutable-handoff", evidence.Image.ManifestDigest);
        VerifyCheck(evidence, runtime.Id, "runtime:config", evidence.Image.ConfigDigest);
        VerifyCheck(evidence, runtime.Id, "runtime:platform", evidence.Image.Platform);
        VerifyCheck(evidence, "template-baseline", "template:reviewed-upstream-baseline", baseline.Sha256);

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
        var api = RequireJar("io.opentelemetry", "opentelemetry-api", "1.62.0", "1.67.0");
        if (groups.Sum(group => group.Group.Replacements.Length) != 5 || api.Group.Replacements.Length != 3
            || RequireJar("io.opentelemetry", "opentelemetry-common", "1.62.0", "1.67.0").Group != api.Group
            || RequireJar("io.opentelemetry", "opentelemetry-context", "1.62.0", "1.67.0").Group != api.Group
            || repair.OriginalSha256 == repair.PristineSha256 || repair.DerivedSha256 == repair.PristineSha256
            || repair.DerivedSha256 == repair.OriginalSha256
            || api.Jar.Original.Sha256 != repair.OriginalSha256 || api.Jar.Replacement.Sha256 != repair.DerivedSha256
            || !recipe.MaterialReferences.Any(m => m.Sha256 == repair.PristineSha256)
            || !recipe.MaterialReferences.Any(m => m.Sha256 == repair.DerivedSha256 && m.CapturedHostInput
                && string.IsNullOrEmpty(m.ExactHttpsUri) && recipe.CapturedHostInputs.Contains(m.Id)))
            throw Invalid();
        RequireJar("com.google.guava", "guava", "33.6.0-jre", "33.7.2-jre");
        RequireJar("org.mariadb.jdbc", "mariadb-java-client", "3.5.10", "3.5.11");

        (ArtifactReplacementGroup Group, ArtifactReplacement Jar) RequireJar(
            string group, string artifact, string original, string replacement)
        {
            var path = $"/opt/keycloak/lib/lib/main/{group}.{artifact}-{original}.jar";
            var coordinate = new ArtifactCoordinate(group, artifact, original, null, "jar");
            foreach (var operation in groups)
            {
                var jar = operation.Group.Replacements.FirstOrDefault(item =>
                    item.Original.Coordinate == coordinate && item.Original.Destination == path
                    && item.Replacement.Coordinate == coordinate with { Version = replacement }
                    && item.Replacement.Destination == path);
                if (jar is null) continue;
                VerifyFile(evidence, operation.Id, path, jar.Replacement.Sha256);
                return (operation.Group, jar);
            }
            throw Invalid();
        }
    }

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
