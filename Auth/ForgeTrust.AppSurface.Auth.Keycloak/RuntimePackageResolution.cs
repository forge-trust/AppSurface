using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>One origin-bound APK rule. Omitting the mode requires an exact version and SHA-256.</summary>
public sealed record RuntimePackageConstraint(string Name, string Origin, string Version, string Mode = "Exact",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sha256 = null);

/// <summary>
/// Independent v1 authorization for the six-package Alpine profile. The seed digest binds the entire reviewed
/// recipe, including all OCI graphs and non-package operations. Only index and package pins can roll.
/// </summary>
public sealed record RuntimeUpdatePolicy(int SchemaVersion, string OwnerApprovalReference, string SeedRecipeSha256,
    string Platform, string Repository, string SigningKeyName, string SigningFingerprint, string Algorithm,
    int MaxAgeSeconds, ImmutableArray<RuntimePackageConstraint> Packages)
{
    /// <summary>Reserved material identity for the independently approved canonical policy digest.</summary>
    public const string MaterialId = "runtime-update-policy";
    internal const string Template = "corretto-alpine";
    /// <summary>The only Keycloak source version supported by this runtime template.</summary>
    internal const string KeycloakVersion = "26.8.2";
    /// <summary>Stable material binding for the signed index across snapshot changes.</summary>
    internal const string IndexMaterialId = "apk-index";
    /// <summary>Exact index name in both the recipe snapshot and the approved repository.</summary>
    internal const string IndexFileName = "APKINDEX.tar.gz";
    internal const string Installed = "lib/apk/db/installed";
    internal static readonly ImmutableArray<string> Names = ["busybox", "busybox-binsh", "libcrypto3", "libssl3", "ssl_client", "zlib"];

    /// <summary>Derive the exact receipt URI from the approved repository including its trailing slash.</summary>
    internal string IndexUri => Repository + IndexFileName;

    /// <summary>Image-relative key location in the pinned runtime, independent of the host filesystem.</summary>
    internal string SigningKeyPath => "etc/apk/keys/" + SigningKeyName;

    /// <summary>Stable local material binding for a managed APK, independent of its selected revision.</summary>
    internal static string PackageMaterialId(string name) => "apk-" + name;

    /// <summary>Translate only the two supported Linux targets to their APK repository architecture.</summary>
    internal static string Architecture(string platform) => platform switch
    {
        "linux/amd64" => "x86_64",
        "linux/arm64" => "aarch64",
        _ => throw new ArgumentException("Unsupported Alpine platform.")
    };

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    /// <summary>Read a bounded, closed policy document. Unknown fields, modes and duplicate names are errors.</summary>
    public static RuntimeUpdatePolicy Read(ReadOnlySpan<byte> bytes)
    {
        RequireJsonSupport();
        if (bytes.Length > 1024 * 1024)
            throw new JsonException("Policy too large.");
        var policy = JsonSerializer.Deserialize<RuntimeUpdatePolicy>(bytes, Json) ?? throw new JsonException();
        policy.Validate();
        return policy;
    }

    /// <summary>Write stable field order, explicit modes and ordinal package order before owner approval.</summary>
    public byte[] Write()
    {
        RequireJsonSupport();
        Validate();
        return JsonSerializer.SerializeToUtf8Bytes(this with { Packages = [.. Packages.OrderBy(x => x.Name, StringComparer.Ordinal)] }, Json);
    }

    /// <summary>Fail before effects on hosts that disable the reflection-based runtime JSON contracts.</summary>
    internal static void RequireJsonSupport()
    {
        if (!JsonSerializer.IsReflectionEnabledByDefault)
            throw KeycloakDiagnostics.Failure(KeycloakFailureCode.Unsupported, KeycloakSafePhase.Validation, Template,
                KeycloakEffectState.None, "Use an untrimmed host with System.Text.Json reflection enabled.");
    }

    internal static bool Digest(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private void Validate()
    {
        if (SchemaVersion != 1 || string.IsNullOrWhiteSpace(OwnerApprovalReference) || !Digest(SeedRecipeSha256)
            || !Digest(SigningFingerprint) || MaxAgeSeconds is < 1 or > 86400
            || Algorithm is not ("RSA" or "RSA256" or "RSA512")
            || SigningKeyName is not { Length: > 0 and <= 128 } || !SigningKeyName.EndsWith(".rsa.pub", StringComparison.Ordinal)
            || SigningKeyName.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or '@'))
            || Repository is null || !Repository.EndsWith($"/alpine/v3.24/main/{Architecture(Platform)}/", StringComparison.Ordinal)
            || Packages.IsDefaultOrEmpty || Packages.Any(x => x is null
                || x.Origin != (x.Name switch { "busybox-binsh" or "ssl_client" => "busybox", "libssl3" or "libcrypto3" => "openssl", _ => x.Name }))
            || !Packages.Select(x => x.Name).Order(StringComparer.Ordinal).SequenceEqual(Names))
            throw KeycloakDiagnostics.Failure(KeycloakFailureCode.Invalid, KeycloakSafePhase.Validation, Template,
                KeycloakEffectState.None, "Review the six Alpine origins, version constraints, exact digests and repository authority.");
        foreach (var package in Packages)
            AlpinePackageSelection.ValidateRule(package);
        KeycloakCanonicalization.CanonicalizeHttpsUri(Repository);
    }
}

/// <summary>
/// Trusted host inputs only. Acquisition binds the exact URI, digest and original UTC fetch time.
/// The host supplies either explicit first use or its protected accepted receipt and complete version floors.
/// </summary>
internal sealed record RuntimeUpdateState(string IndexUri, string SnapshotDigest, DateTimeOffset AcquiredUtc,
    bool FirstUse, string? PreviousReceiptDigest, ImmutableDictionary<string, string> HighWater, string? Scope = null);

/// <summary>Exact candidate and replay inputs. Neither a passing inspection nor an acceptance record.</summary>
internal sealed record RuntimePackageResolution(KeycloakSecurityRecipe Seed, RuntimeUpdatePolicy Update,
    RuntimeUpdateState State, KeycloakSecurityRecipe Recipe, KeycloakCaptureInputs Bindings,
    ImmutableArray<AlpinePackage> Inventory)
{
    /// <summary>Reserved trust identity for the preview receipt reproduced from private copies during capture.</summary>
    internal const string MaterialId = "runtime-resolution";

    /// <summary>Use the same package changes in the public preview and durable receipt.</summary>
    internal object PackageChanges()
    {
        var profile = Recipe.Operations.OfType<KeycloakOperation.RuntimeProfileOperation>().Single().Profile;
        return profile.RequiredPackages.Select(p => new
        {
            name = p.Name,
            previousVersion = State.HighWater.GetValueOrDefault(p.Name),
            resolvedVersion = p.Version,
            mode = Update.Packages.Single(x => x.Name == p.Name).Mode,
            sha256 = p.Sha256
        });
    }

    /// <summary>Produce a path-free receipt. Supply the plan digest only after a successful capture.</summary>
    internal byte[] Write(string? planDigest = null, string? capturePolicyDigest = null)
    {
        var policyBytes = Update.Write();
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            platform = Update.Platform,
            policyDigest = KeycloakSecurity.Hash(policyBytes),
            snapshotDigest = State.SnapshotDigest,
            acquiredUtc = State.AcquiredUtc,
            previousReceiptDigest = State.PreviousReceiptDigest,
            scope = State.Scope,
            indexUri = State.IndexUri,
            seed = JsonSerializer.Deserialize<JsonElement>(KeycloakCanonicalJson.Write(Seed)),
            recipe = JsonSerializer.Deserialize<JsonElement>(KeycloakCanonicalJson.Write(Recipe)),
            capturePolicyDigest,
            policy = JsonSerializer.Deserialize<JsonElement>(policyBytes),
            recipeDigest = KeycloakSecurity.Hash(KeycloakCanonicalJson.Write(Recipe)),
            planDigest,
            packages = PackageChanges(),
            inventory = Inventory.Select(p => new
            {
                name = p.Name,
                version = p.Version,
                architecture = p.Architecture,
                origin = p.Origin,
                checksum = p.Checksum,
                dependencies = p.Dependencies,
                provides = p.Provides
            })
        });
    }
}

public static partial class KeycloakSecurity
{
    /// <summary>
    /// Preview a host-acquired snapshot against one approved seed. Bindings supply local files for the
    /// index and the selected packages by stable material ID. No image build or acceptance side effect.
    /// </summary>
    internal static async Task<RuntimePackageResolution> ResolveRuntimePackagesAsync(KeycloakSecurityRecipe seed,
        KeycloakMaterialTrustPolicy trust, KeycloakCaptureInputs bindings, RuntimeUpdatePolicy update,
        RuntimeUpdateState state, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Authorize(seed, trust, update, state);
            KeycloakRecipeValidation.Validate(bindings);
            Require(bindings.ReviewedRecipeId == update.SeedRecipeSha256, "Unreviewed seed bindings.");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stop.CancelAfter(TimeSpan.FromSeconds(seed.ResourceLimits.MaxOperationSeconds));
            using var disk = TemporaryDiskBudget.BeginInvocation();
            var local = bindings.LocalInputs.ToDictionary(x => x.MaterialId, StringComparer.Ordinal);
            var baseline = await VerifySeedAsync(seed, trust, update, local, stop.Token).ConfigureAwait(false);
            return await ResolveAlpineAsync(seed, update, state, bindings, baseline, id => local[id].LocalPath, stop.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or KeyNotFoundException)
        {
            throw KeycloakDiagnostics.Failure(KeycloakFailureCode.MaterialUnavailable, KeycloakSafePhase.Acquisition,
                RuntimeUpdatePolicy.Template, KeycloakEffectState.None, "Supply the bound Alpine index, runtime and selected packages.");
        }
        catch (Exception ex)
        {
            throw KeycloakDiagnostics.Map(ex, KeycloakSafePhase.Acquisition, RuntimeUpdatePolicy.Template, KeycloakEffectState.None);
        }
    }

    // Preview uses the same private-copy boundary as capture. A graph-equivalent repack still
    // requires approval of its exact archive bytes. The rolling APK inputs are checked separately.
    private static async Task<ObservedOciImage> VerifySeedAsync(KeycloakSecurityRecipe seed,
        KeycloakMaterialTrustPolicy trust, RuntimeUpdatePolicy update,
        Dictionary<string, KeycloakLocalInputBinding> local, CancellationToken token)
    {
        var files = new List<CaptureFile>();
        var rolling = RollingIds(seed);
        foreach (var item in seed.MaterialReferences)
        {
            token.ThrowIfCancellationRequested();
            if (rolling.Contains(item.Id))
                continue;
            var bound = local[item.Id];
            OciLayout.RequireNoLinks(bound.LocalPath);
            var length = new FileInfo(bound.LocalPath).Length;
            Require(bound.MaxBytes <= item.MaxBytes && length <= bound.MaxBytes && length <= seed.ResourceLimits.MaxMaterialBytes,
                "Local file exceeds its material binding.");
            Require(bound.Sha256 == item.Sha256, "Fixed material differs from reviewed seed.");
            files.Add(new(item.Id, bound.LocalPath, item.Sha256, length, 420));
        }

        var directory = Material(PrivateTemporaryRoot(), "alpine-preview-" + Guid.NewGuid().ToString("N"));
        using var snapshot = await SnapshotStore.CaptureAsync(files, update.SeedRecipeSha256, Hash(update.Write()),
            directory, token).ConfigureAwait(false);
        try
        {
            return VerifyCapturedInputs(seed, trust, directory, token, update)
                ?? throw new InvalidDataException("Missing Alpine runtime.");
        }
        finally
        {
            CleanOwned(directory);
        }
    }

    private static HashSet<string> RollingIds(KeycloakSecurityRecipe seed) =>
        Profile(seed).RequiredPackages.Select(x => x.MaterialId!).Append(RuntimeUpdatePolicy.IndexMaterialId).ToHashSet(StringComparer.Ordinal);

    /// <summary>Verify host authority again and repeat resolution on private copies before publishing a snapshot.</summary>
    internal static async Task<CapturedKeycloakPlan> CaptureAsync(RuntimePackageResolution candidate,
        KeycloakMaterialTrustPolicy trust, string ownedDirectory, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Authorize(candidate.Seed, trust, candidate.Update, candidate.State);
            KeycloakRecipeValidation.Validate(candidate.Recipe);
            Require(candidate.Recipe.MaterialReferences.All(x => x.CapturedHostInput), "Only local capture is supported.");
            var digests = trust.MaterialSha256ByIdentity.ToBuilder();
            foreach (var package in Profile(candidate.Recipe).RequiredPackages)
                digests[package.MaterialId!] = package.Sha256;
            digests[RuntimeUpdatePolicy.IndexMaterialId] = candidate.State.SnapshotDigest;
            digests[RuntimePackageResolution.MaterialId] = Hash(candidate.Write());
            return await CaptureCoreAsync(candidate.Recipe, trust with { MaterialSha256ByIdentity = digests.ToImmutable() },
                candidate.Bindings, ownedDirectory, candidate, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw KeycloakDiagnostics.Map(ex, KeycloakSafePhase.Capture, RuntimeUpdatePolicy.Template, KeycloakEffectState.None);
        }
    }

    private static RuntimeProfile Profile(KeycloakSecurityRecipe recipe) =>
        recipe.Operations.OfType<KeycloakOperation.RuntimeProfileOperation>().Single().Profile;

    private static HashSet<string> AlpinePaths(RuntimeUpdatePolicy update) =>
        [RuntimeUpdatePolicy.Installed, update.SigningKeyPath];

    private static void Authorize(KeycloakSecurityRecipe seed, KeycloakMaterialTrustPolicy trust, RuntimeUpdatePolicy update,
        RuntimeUpdateState state)
    {
        AuthorizePolicy(seed, trust, update);
        ValidateReceipt(update, state, requireFresh: true);
    }

    private static void ValidateReceipt(RuntimeUpdatePolicy update, RuntimeUpdateState state, bool requireFresh)
    {
        var now = DateTimeOffset.UtcNow;
        if (state is null || state.IndexUri != update.IndexUri
            || !RuntimeUpdatePolicy.Digest(state.SnapshotDigest) || state.AcquiredUtc.Offset != TimeSpan.Zero
            || state.AcquiredUtc == default || state.AcquiredUtc > now
            || requireFresh && now - state.AcquiredUtc > TimeSpan.FromSeconds(update.MaxAgeSeconds))
            throw KeycloakDiagnostics.Failure(KeycloakFailureCode.ProvenanceRejected, KeycloakSafePhase.Acquisition,
                RuntimeUpdatePolicy.Template, KeycloakEffectState.None,
                "Restore the original authenticated fetch receipt for " + update.Platform);
        ValidateHistory(state);
    }

    private static void AuthorizePolicy(KeycloakSecurityRecipe seed, KeycloakMaterialTrustPolicy trust, RuntimeUpdatePolicy update)
    {
        KeycloakRecipeValidation.Validate(seed);
        KeycloakRecipeValidation.Validate(trust);
        var policyDigest = Hash(update.Write());
        if (seed.KeycloakVersion != RuntimeUpdatePolicy.KeycloakVersion || update.Platform != seed.SourceImage.Platform
            || update.SeedRecipeSha256 != Hash(KeycloakCanonicalJson.Write(seed))
            || update.OwnerApprovalReference != trust.OwnerApprovalReference
            || trust.MaterialSha256ByIdentity.GetValueOrDefault(RuntimeUpdatePolicy.MaterialId) != policyDigest
            || !trust.SigningFingerprints.Contains(update.SigningFingerprint) || trust.WithdrawnKeys.Contains(update.SigningFingerprint)
            || !trust.SigningAlgorithms.Contains(update.Algorithm)
            || Profile(seed).RepositorySnapshots.Single().SigningFingerprint != update.SigningFingerprint
            || Profile(seed).TemplateName != RuntimeUpdatePolicy.Template
            || Profile(seed).RepositorySnapshots.Single().ExactHttpsUri != update.IndexUri)
            throw KeycloakDiagnostics.Failure(KeycloakFailureCode.ProvenanceRejected, KeycloakSafePhase.Acquisition,
                RuntimeUpdatePolicy.Template, KeycloakEffectState.None,
                "Review owner approval, signing authority and original authenticated fetch receipt for " + update.Platform);

        try
        {
            _ = VerifyAuthorizedUri(update.IndexUri, trust);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            throw KeycloakDiagnostics.Failure(KeycloakFailureCode.ProvenanceRejected, KeycloakSafePhase.Acquisition,
                RuntimeUpdatePolicy.Template, KeycloakEffectState.None,
                "Restore approval for the exact Alpine repository origin and path for " + update.Platform);
        }
        var rolling = RollingIds(seed);
        var images = seed.RuntimeFrontendOciIdentities.Concat(Profile(seed).RuntimeOciIdentities);
        if (rolling.Contains(seed.SourceImage.IndexMaterialId!) || rolling.Contains(seed.SourceImage.ArchiveMaterialId!)
            || images.Any(x => rolling.Contains(x.ArchiveMaterialId!) || rolling.Contains(x.IndexMaterialId!))
            || seed.ThemeInputs.Any(x => rolling.Contains(x.LocalInputId!))
            || seed.TemplateBaseline is { } baseline && rolling.Contains(baseline.MaterialId))
            throw RuntimeDenial();
        foreach (var item in seed.MaterialReferences)
            if (!item.CapturedHostInput || item.Id is RuntimePackageResolution.MaterialId or RuntimeUpdatePolicy.MaterialId
                || (!rolling.Contains(item.Id) && trust.MaterialSha256ByIdentity.GetValueOrDefault(item.Id) != item.Sha256))
                throw KeycloakDiagnostics.Failure(KeycloakFailureCode.ProvenanceRejected, KeycloakSafePhase.Acquisition,
                    RuntimeUpdatePolicy.Template, KeycloakEffectState.None,
                    "Require local material and independent exact approval for all fixed inputs.");
    }

    private static void ValidateHistory(RuntimeUpdateState state)
    {
        if (state.HighWater is null || (state.FirstUse
                ? state.PreviousReceiptDigest is not null || !state.HighWater.IsEmpty
                : !RuntimeUpdatePolicy.Digest(state.PreviousReceiptDigest)
                    || !state.HighWater.Keys.Order(StringComparer.Ordinal).SequenceEqual(RuntimeUpdatePolicy.Names)
                    || state.HighWater.Values.Any(x => !AlpinePackageSelection.ValidVersion(x))))
            throw KeycloakDiagnostics.Failure(KeycloakFailureCode.Conflict, KeycloakSafePhase.Acquisition,
                RuntimeUpdatePolicy.Template, KeycloakEffectState.None, "Restore the protected accepted receipt and its complete version floors.");
    }

    private static async Task<RuntimePackageResolution> ResolveAlpineAsync(KeycloakSecurityRecipe seed,
        RuntimeUpdatePolicy update, RuntimeUpdateState state, KeycloakCaptureInputs bindings,
        ObservedOciImage baseline, Func<string, string> path, CancellationToken token,
        Func<AlpinePackage, Task>? acquire = null, RuntimeProfile? retained = null)
    {
        var limits = seed.ResourceLimits;
        var profile = Profile(seed);
        var key = Target(baseline, update.SigningKeyPath);
        var installed = AlpineRepository.Inventory(Target(baseline, RuntimeUpdatePolicy.Installed), installed: true, token);
        var index = await ReadAsync(RuntimeUpdatePolicy.IndexMaterialId, AlpineRepository.IndexLimit).ConfigureAwait(false);
        Require(Hash(index) == state.SnapshotDigest, "Acquired snapshot differs.");
        var candidates = AlpineRepository.Index(index, key, update, limits, token);
        var architecture = RuntimeUpdatePolicy.Architecture(update.Platform);
        // Replay has an independently pinned, previously verified resolution. Check only its exact members.
        var selected = AlpinePackageSelection.Select(update.Packages, candidates, installed, state.HighWater,
            architecture, token, retained);
        // The signed busybox-binsh control may say noarch, but the recipe binds the target-specific index.
        if (selected.Any(item => item.Architecture != architecture))
            throw KeycloakDiagnostics.Failure(KeycloakFailureCode.Unsupported, KeycloakSafePhase.Acquisition,
                RuntimeUpdatePolicy.Template, KeycloakEffectState.None, "Use target-specific Alpine index records for all six packages.");
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal) { [RuntimeUpdatePolicy.IndexMaterialId] = state.SnapshotDigest };
        var portableBinsh = installed.SingleOrDefault(p => p.IsPortableBinsh);
        var installedSelection = new List<AlpinePackage>();
        var packages = ImmutableArray.CreateBuilder<RuntimePackageSpec>();
        foreach (var item in selected.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            var id = RuntimeUpdatePolicy.PackageMaterialId(item.Name);
            if (acquire is not null)
                await acquire(item).ConfigureAwait(false);
            var bytes = await ReadAsync(id, AlpineRepository.PackageLimit).ConfigureAwait(false);
            var hash = Hash(bytes);
            var rule = update.Packages.Single(x => x.Name == item.Name);
            Require(rule.Sha256 is null || hash == rule.Sha256, "Exact APK digest differs.");
            var verified = AlpineRepository.Package(bytes, item, key, update, limits, token);
            if (portableBinsh is not null && item.Name == portableBinsh.Name && item.Version == portableBinsh.Version
                && verified.Architecture != portableBinsh.Architecture)
                throw KeycloakDiagnostics.Failure(KeycloakFailureCode.Conflict, KeycloakSafePhase.Acquisition,
                    RuntimeUpdatePolicy.Template, KeycloakEffectState.None,
                    "Check the retained busybox-binsh architecture against the signed APK control.");
            installedSelection.Add(item with { Architecture = verified.Architecture });
            hashes.Add(id, hash);
            packages.Add(new(item.Name, item.Version, hash, item.Architecture) { MaterialId = id });
        }

        var resolved = profile with
        {
            RepositorySnapshots = [profile.RepositorySnapshots.Single() with { Sha256 = state.SnapshotDigest }],
            RequiredPackages = packages.ToImmutable()
        };
        var recipe = seed with
        {
            MaterialReferences = [.. seed.MaterialReferences.Select(m => m with { Sha256 = hashes.GetValueOrDefault(m.Id, m.Sha256) })],
            Operations = [.. seed.Operations.Select(x => x is KeycloakOperation.RuntimeProfileOperation
                ? new KeycloakOperation.RuntimeProfileOperation(resolved) : x)]
        };
        var inputs = bindings with
        {
            ReviewedRecipeId = Hash(KeycloakCanonicalJson.Write(recipe)),
            LocalInputs = [.. bindings.LocalInputs.Select(b => b with { Sha256 = hashes.GetValueOrDefault(b.MaterialId, b.Sha256) })]
        };
        var inventory = installed.Where(x => !hashes.ContainsKey(RuntimeUpdatePolicy.PackageMaterialId(x.Name))).Concat(installedSelection);
        return new(seed, update, state, recipe, inputs, [.. inventory.OrderBy(x => x.Name, StringComparer.Ordinal)]);

        async Task<byte[]> ReadAsync(string id, int ceiling)
        {
            var file = path(id);
            OciLayout.RequireNoLinks(file);
            await using var stream = File.OpenRead(file);
            var material = seed.MaterialReferences.Single(x => x.Id == id);
            var bound = bindings.LocalInputs.Single(x => x.MaterialId == id);
            Require(bound.MaxBytes <= material.MaxBytes && stream.Length <= ceiling && stream.Length <= bound.MaxBytes
                && stream.Length <= limits.MaxMaterialBytes,
                "Alpine material exceeds profile.");
            var data = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
            Require(stream.ReadByte() == -1, "Alpine material grew during verification.");
            return data;
        }
    }

    private static byte[] Target(ObservedOciImage image, string path) =>
        image.Entries.SingleOrDefault(x => x.Path == path && x.Type == "file")?.TargetedPayload
            ?? throw new InvalidDataException("Missing runtime database or pinned key.");
}
