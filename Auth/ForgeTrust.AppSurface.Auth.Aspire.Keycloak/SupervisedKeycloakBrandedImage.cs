using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakOwnership;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Approval for one test-owned volume prepared for 26.8.2 on a specific daemon.</summary>
internal sealed record SupervisedKeycloakVolumeReview(string DaemonId, VolumeIdentity Identity);

/// <summary>Independent approval for one captured plan, final image, two public HTTPS origins and optional test data.</summary>
/// <remarks>The plan digest covers the recipe, policy and bytes. Never derive these pins from candidate evidence.</remarks>
internal sealed record SupervisedKeycloakImageReview(
    string PlanDigest, AppSurfaceKeycloakImageReference Image, string LegalOrigin, string SupportOrigin,
    SupervisedKeycloakVolumeReview? ExistingVolume = null);

/// <summary>Binds one reviewed branded server to in-process security inspection. Internal pending live qualification.</summary>
/// <remarks>Only the local platform manifest may run. Repository identity is retained for theme comparison.
/// No serialized evidence, shell arguments, arbitrary environment keys or credential values are accepted.</remarks>
internal sealed class SupervisedKeycloakBrandedImage
{
    internal const string Entrypoint = "/opt/keycloak/bin/appsurface-entrypoint.sh";
    private const string WrapperSha256 = "31a2dbb4efe0a79b291c9ec3edb4be889686bfe51361a19aad7ca512673dcd6d";
    private const string SourceIndex = "sha256:7e66a96e4739239070aeaf72e4c5decf0f7f682cfc725b9f7ea2b336eaba38b3";
    private const string RuntimeIndex = "sha256:600e99e39da14b6a909027a924136c423e9334cb7347a8a77d5908bdaa3011b7";
    private const string Privacy = "APPSURFACE_PRIVACY_URL";
    private const string Terms = "APPSURFACE_TERMS_URL";
    private const string Support = "APPSURFACE_SUPPORT_URL";
    private readonly string _repositoryDigest;
    private readonly ImmutableArray<KeycloakThemeInput> _inputs;
    private readonly string _baselineSha256;
    private readonly SupervisedKeycloakVolumeReview? _existingVolume;

    /// <summary>The inspected Linux ARM64 platform manifest, used directly by local Docker.</summary>
    internal string ManifestDigest { get; }

    /// <summary>The three public links derived solely from independently reviewed origins.</summary>
    internal ImmutableDictionary<string, string> Environment { get; }

    /// <summary>Nonsecret marker projection used again during stopped inventory and guarded recovery.</summary>
    internal string ExpectedLaunchDigest => LaunchDigest([Entrypoint], Environment.Select(pair => pair.Key + "=" + pair.Value))!;

    private SupervisedKeycloakBrandedImage(SupervisedKeycloakImageReview review, KeycloakSecurityRecipe recipe)
    {
        _repositoryDigest = review.Image.RepositoryDigest;
        ManifestDigest = "sha256:" + review.Image.Sha256;
        _inputs = recipe.ThemeInputs;
        _baselineSha256 = recipe.TemplateBaseline!.Sha256;
        _existingVolume = review.ExistingVolume;
        Environment = ImmutableDictionary<string, string>.Empty
            .Add(Privacy, review.LegalOrigin + "/privacy/")
            .Add(Terms, review.LegalOrigin + "/terms/")
            .Add(Support, review.SupportOrigin + "/support/");
    }

    /// <summary>Checks the inspected plan against the review and the in-process result of the bounded API repair.</summary>
    internal static SupervisedKeycloakBrandedImage Bind(SupervisedKeycloakImageReview review,
        CapturedKeycloakPlan plan, VerifiedKeycloakImageEvidence evidence, OpenTelemetryApiRepair repair)
    {
        if (plan.Digest != review.PlanDigest || evidence.Image.ManifestDigest != "sha256:" + review.Image.Sha256
            || review.LegalOrigin != "https://orchard.example" || review.SupportOrigin != "https://help.orchard.example")
            throw Invalid();

        VerifyInspection(plan, evidence);
        VerifyRecipe(plan.Recipe, evidence);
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

    private static void VerifyRecipe(KeycloakSecurityRecipe recipe, VerifiedKeycloakImageEvidence evidence)
    {
        var runtimes = recipe.Operations.OfType<KeycloakOperation.RuntimeProfileOperation>().ToArray();
        if (recipe.KeycloakVersion != "26.8.2" || recipe.SourceImage.Index != SourceIndex
            || runtimes is not [
                {
                    Profile:
                    {
                        TemplateName: "corretto-alpine", Version: "1",
                        RuntimeOciIdentities: [{ Platform: "linux/arm64", Digest: RuntimeIndex }]
                    }
                }]
            || recipe.EntrypointPath != Entrypoint
            || recipe.TemplateBaseline is not { Entry: "theme/base/login/footer.ftl" } baseline
            || baseline.Sha256 != evidence.TemplateBaselineSha256
            || !recipe.ThemeInputs.Any(input => input.DestinationPath == Entrypoint && input.Sha256 == WrapperSha256))
            throw Invalid();

        // The inspector compares the image configuration to EntrypointPath and verifies file modes and ownership.
        foreach (var input in recipe.ThemeInputs)
            VerifyFile(evidence, input.Id, input.DestinationPath, input.Sha256);
    }

    private static void VerifyFile(VerifiedKeycloakImageEvidence evidence, string owner, string? path, string sha256)
    {
        if (path is null || !evidence.Checks.Any(check => check.Id == "file:" + path.TrimStart('/')
            && check.OperationId == owner && check.Expected == "sha256:" + sha256 && check.Observed == check.Expected))
            throw Invalid();
    }

    private static void VerifyJava(KeycloakSecurityRecipe recipe, VerifiedKeycloakImageEvidence evidence,
        OpenTelemetryApiRepair repair)
    {
        // Capture validates original files and enforces unique destinations and a closed membership per group.
        var groups = recipe.Operations.OfType<KeycloakOperation.ArtifactReplacementGroupOperation>().ToArray();
        var api = RequireJar("io.opentelemetry", "opentelemetry-api", "1.62.0", "1.67.0");
        if (api.Group.Replacements.Length != 3
            || RequireJar("io.opentelemetry", "opentelemetry-common", "1.62.0", "1.67.0").Group != api.Group
            || RequireJar("io.opentelemetry", "opentelemetry-context", "1.62.0", "1.67.0").Group != api.Group
            || api.Jar.Original.Sha256 != repair.OriginalSha256 || api.Jar.Replacement.Sha256 != repair.DerivedSha256
            || !recipe.MaterialReferences.Any(m => m.Sha256 == repair.PristineSha256)
            || !recipe.MaterialReferences.Any(m => m.Sha256 == repair.DerivedSha256 && m.CapturedHostInput))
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
                    item.Original.Coordinate == coordinate && item.Replacement.Coordinate.Version == replacement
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
        if (image.RepositoryDigest != _repositoryDigest
            || baseline?.Files is not [{ RelativePath: "login/footer.ftl" } member] || member.Sha256 != _baselineSha256
            || !manifest.Files.Any(file => file.RelativePath == member.RelativePath))
            throw Invalid();

        var prefix = AppSurfaceKeycloakThemeRegistrationState.GetContainerDirectory(manifest.ThemeName) + "/";
        if (_inputs.Count(input => input.DestinationPath!.StartsWith(prefix, StringComparison.Ordinal)) != manifest.Files.Count
            || manifest.Files.Any(file => !_inputs.Any(input =>
                input.DestinationPath == prefix + file.RelativePath && input.Sha256 == file.Sha256)))
            throw Invalid();
    }

    /// <summary>Rejects a changed Docker image ID at both preflight and recorded server creation.</summary>
    internal void VerifyLocalId(string imageId)
    {
        if (imageId != ManifestDigest) throw Invalid();
    }

    /// <summary>Projects only the expected wrapper and unique public values from Docker inspection into a marker digest.</summary>
    /// <remarks>Ignore unrelated environment values. Missing, duplicated or malformed keys cannot prove a launch.</remarks>
    internal static string? LaunchDigest(string?[] entrypoint, IEnumerable<string?> environment)
    {
        if (entrypoint is not [Entrypoint]) return null;
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var value in environment)
        {
            if (value is null) return null;
            var separator = value.IndexOf('=');
            var key = separator < 0 ? value : value[..separator];
            if (key is Privacy or Terms or Support && (separator < 0 || !links.TryAdd(key, value))) return null;
        }
        if (links.Count != 3) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { Entrypoint, links[Privacy], links[Terms], links[Support] });
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>Refuses any unapproved existing volume or missing approved volume before creation or reservation.</summary>
    /// <remarks>Only a fresh or disposable run may omit both the review and the Docker observation.</remarks>
    internal void VerifyVolume(string daemonId, SupervisedVolume? existing)
    {
        if (_existingVolume is null && existing is null) return;
        if (existing is null || _existingVolume is not { Identity: { Root: not null } expected } review)
            throw Invalid();

        if (string.IsNullOrWhiteSpace(review.DaemonId) || !SupervisedDocker.IsSupportedVolumeName(expected.Name)
            || string.IsNullOrWhiteSpace(expected.CreatedAt) || expected.Mountpoint is not ['/', ..])
            throw Invalid();

        var approved = new SupervisedVolume(expected.Name, "local", "local", expected.CreatedAt, expected.Mountpoint);
        if (review.DaemonId != daemonId || existing != approved)
            throw Invalid();
    }

    /// <summary>Checks the read-only worker's physical root observation before exposing any reviewed data to a server.</summary>
    internal void VerifyVolumeRoot(VolumeIdentity? actual)
    {
        if (_existingVolume is not null && (actual?.Root is null || _existingVolume.Identity != actual)) throw Invalid();
    }

    private static AppSurfaceKeycloakException Invalid() => new(AppSurfaceKeycloakDiagnosticCodes.InvalidThemeConfiguration,
        "The branded server does not match its reviewed plan, image, theme, public origins or test volume. Recheck the branded image handoff.");
}
