using System.Collections.Immutable;
using System.Text.Json;
using ForgeTrust.AppSurface.Core.Embedded;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

public static partial class KeycloakSecurity
{
    private const string ReceiptFile = "resolution.json";

    /// <summary>
    /// Recheck a preview on private copies and publish its receipt and digest-addressed inputs together
    /// under an absent, host-owned directory. Pin the returned ResolutionDigest separately for replay.
    /// Capture never advances acceptance. Dispose the returned plan after use.
    /// </summary>
    public static async Task<CapturedKeycloakPlan> CaptureAsync(RuntimePackageCandidate candidate,
        KeycloakMaterialTrustPolicy trust, string ownedDirectory, CancellationToken cancellationToken = default)
    {
        string? stage = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var disk = TemporaryDiskBudget.BeginInvocation();
            var resolution = candidate.Resolution;
            using var stop = RuntimeDeadline(resolution.Seed, cancellationToken);
            var token = stop.Token;
            candidate.Acceptance.Read(resolution.Seed, token);
            var destination = Path.GetFullPath(ownedDirectory);
            OciLayout.RequireNoLinks(destination);
            if (Path.Exists(destination))
                throw RuntimeAcceptance.Conflict();
            stage = PathUtils.PathUnder(Path.GetDirectoryName(destination)!, ".runtime-" + Guid.NewGuid().ToString("N"));
            using var plan = await CaptureAsync(resolution, trust, PathUtils.PathUnder(stage, "objects"), token)
                .ConfigureAwait(false);
            var receipt = plan.Resolution!.Write(plan.Digest, plan.PolicyDigest);
            Require(receipt.Length <= RuntimeAcceptance.ReceiptLimit, "Resolution exceeds retention limit.");
            TemporaryDiskBudget.Account(receipt.Length);
            await File.WriteAllBytesAsync(PathUtils.PathUnder(stage, ReceiptFile), receipt, token).ConfigureAwait(false);
            var snapshot = new SnapshotHandle(PathUtils.PathUnder(destination, "objects"), plan.Digest, plan.Snapshot.Files,
                plan.RecipeDigest, plan.PolicyDigest)
            { ByDigest = true };
            var result = new CapturedKeycloakPlan(snapshot, plan.Recipe, plan.Policy)
            {
                Resolution = plan.Resolution,
                Corretto = plan.Corretto,
                ResolutionDigest = Hash(receipt)
            };
            Authorize(resolution.Seed, trust, resolution.Update, resolution.State);
            candidate.Acceptance.Read(resolution.Seed, token);
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, destination);
            stage = null;
            return result;
        }
        catch (Exception ex)
        {
            throw RuntimeFailure(ex, KeycloakSafePhase.Capture);
        }
        finally
        {
            CleanOwned(stage);
        }
    }

    /// <summary>
    /// Reopen the accepted head or a separately pinned pending capture against the same predecessor.
    /// Supply the protected digest from capture, never a digest computed from an untrusted directory.
    /// Rechecks current authority, retained signatures, exact inventory and plan without network or new selection.
    /// </summary>
    public static Task<CapturedKeycloakPlan> ReopenRuntimeAsync(string directory, string expectedReceiptDigest,
        KeycloakMaterialTrustPolicy trust, RuntimeAcceptance acceptance, CancellationToken cancellationToken = default) =>
        ReopenRuntimeCoreAsync(directory, expectedReceiptDigest, trust, acceptance, null, cancellationToken);

    /// <summary>
    /// Rebuild a specific previously accepted ancestor under current authorization. This returns an
    /// inspection-ready plan only. The approved policy and protected automatic floors remain unchanged.
    /// </summary>
    public static Task<CapturedKeycloakPlan> ReopenRollbackAsync(string directory, RuntimeRollbackApproval approval,
        KeycloakMaterialTrustPolicy trust, RuntimeAcceptance acceptance, CancellationToken cancellationToken = default) =>
        approval is null || !RuntimeUpdatePolicy.Digest(approval.TargetReceiptDigest)
            ? Task.FromException<CapturedKeycloakPlan>(RuntimeDenial())
            : ReopenRuntimeCoreAsync(directory, approval.TargetReceiptDigest, trust, acceptance, approval, cancellationToken);

    private static async Task<CapturedKeycloakPlan> ReopenRuntimeCoreAsync(string directory, string expected,
        KeycloakMaterialTrustPolicy trust, RuntimeAcceptance acceptance, RuntimeRollbackApproval? rollback,
        CancellationToken cancellationToken)
    {
        string? scratch = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (acceptance is null)
                throw RuntimeDenial();
            using var disk = TemporaryDiskBudget.BeginInvocation();
            var root = Path.GetFullPath(directory);
            var bytes = RuntimeAcceptance.ReadReceipt(PathUtils.PathUnder(root, ReceiptFile), cancellationToken);
            Require(Hash(bytes) == expected, "Retained receipt differs.");
            using var document = JsonDocument.Parse(bytes);
            var receipt = document.RootElement;
            byte[] Field(string name) => JsonSerializer.SerializeToUtf8Bytes(receipt.GetProperty(name));
            var seed = KeycloakCanonicalJson.ReadRecipe(Field("seed"));
            using var stop = RuntimeDeadline(seed, cancellationToken);
            var token = stop.Token;
            var update = RuntimeUpdatePolicy.Read(Field("policy"));
            AuthorizePolicy(seed, trust, update);
            var state = CheckReplay(receipt, seed, acceptance, rollback, expected, token);
            ValidateReceipt(update, state, requireFresh: false);
            var recipe = KeycloakCanonicalJson.ReadRecipe(Field("recipe"));
            // Authorize every fixed byte before the OCI reader can grant the Corretto module allowance.
            var rolling = RollingIds(seed);
            Require(seed.MaterialReferences.Where(x => !rolling.Contains(x.Id)).OrderBy(x => x.Id, StringComparer.Ordinal)
                .SequenceEqual(recipe.MaterialReferences.Where(x => !rolling.Contains(x.Id)).OrderBy(x => x.Id, StringComparer.Ordinal)),
                "Retained fixed materials differ from approved seed.");
            var objects = PathUtils.PathUnder(root, "objects");
            var inputs = KeycloakCaptureInputs.Create(Hash(KeycloakCanonicalJson.Write(recipe)),
                recipe.MaterialReferences.Select(m => new KeycloakLocalInputBinding(m.Id,
                    PathUtils.PathUnder(objects, m.Sha256), m.Sha256, m.MaxBytes)));
            var files = inputs.LocalInputs.Select(input =>
            {
                OciLayout.RequireNoLinks(input.LocalPath);
                var length = new FileInfo(input.LocalPath).Length;
                Require(length <= input.MaxBytes && length <= seed.ResourceLimits.MaxMaterialBytes,
                    "Retained object exceeds binding.");
                return new SnapshotFile(input.MaterialId, input.Sha256, length, 420);
            }).ToImmutableArray();
            var policyDigest = receipt.GetString("capturePolicyDigest");
            var planDigest = Hash(SnapshotStore.CanonicalManifest(files, inputs.ReviewedRecipeId, policyDigest));
            Require(planDigest == receipt.GetString("planDigest"), "Retained plan differs.");
            var snapshot = new SnapshotHandle(objects, planDigest, files, inputs.ReviewedRecipeId, policyDigest)
            { ByDigest = true };
            scratch = PathUtils.PathUnder(PrivateTemporaryRoot(), "alpine-replay-" + Guid.NewGuid().ToString("N"));
            await SnapshotStore.CopyForUseAsync(snapshot, scratch, token).ConfigureAwait(false);
            var baseline = VerifyCapturedInputs(seed, trust, scratch, token, update)!;
            var verified = await ResolveAlpineAsync(seed, update, state, inputs, baseline,
                id => Material(scratch, id), token, retained: Profile(recipe)).ConfigureAwait(false);
            Require(verified.Write(planDigest, policyDigest).AsSpan().SequenceEqual(bytes),
                "Retained resolution does not reproduce the exact signed inputs.");
            token.ThrowIfCancellationRequested();
            return new CapturedKeycloakPlan(snapshot, verified.Recipe, trust)
            { Resolution = verified, Corretto = baseline.Corretto, ResolutionDigest = expected };
        }
        catch (Exception ex)
        {
            throw RuntimeFailure(ex, KeycloakSafePhase.Capture);
        }
        finally
        {
            CleanOwned(scratch);
        }
    }

    private static RuntimeUpdateState CheckReplay(JsonElement receipt, KeycloakSecurityRecipe seed,
        RuntimeAcceptance acceptance, RuntimeRollbackApproval? rollback, string expected, CancellationToken token)
    {
        if (receipt.GetString("scope") != acceptance.Scope)
            throw RuntimeAcceptance.Conflict();
        if (rollback is not null && (acceptance.Previous is null || rollback.CurrentReceiptDigest != acceptance.Previous
            || expected == acceptance.Previous))
            throw RuntimeDenial();
        var current = acceptance.Read(seed, token, rollback?.TargetReceiptDigest);
        var previous = receipt.GetProperty("previousReceiptDigest").GetString();
        var floors = receipt.GetProperty("packages").EnumerateArray()
            .Where(x => x.GetProperty("previousVersion").ValueKind != JsonValueKind.Null)
            .ToImmutableDictionary(x => x.GetString("name"), x => x.GetString("previousVersion"), StringComparer.Ordinal);
        if (rollback is null && expected != acceptance.Previous
            && (previous != acceptance.Previous || !SameFloors(floors, current)))
            throw RuntimeAcceptance.Conflict();
        var state = new RuntimeUpdateState(receipt.GetString("indexUri"), receipt.GetString("snapshotDigest"),
            receipt.GetProperty("acquiredUtc").GetDateTimeOffset(), previous is null, previous, floors, acceptance.Scope);
        return state;
    }

    private static bool SameFloors(ImmutableDictionary<string, string> left, ImmutableDictionary<string, string> right) =>
        left.Count == right.Count && left.All(x => right.GetValueOrDefault(x.Key) == x.Value);

    /// <summary>
    /// Advance one protected scope after independent host approval of the exact inspected image.
    /// Reopens the retained archive under current trust before atomic compare-and-swap. Retain the returned
    /// receipt SHA-256 in the host's protected configuration for the next Resume call.
    /// </summary>
    public static async Task<string> AcceptRuntimeAsync(string directory, KeycloakMaterialTrustPolicy trust,
        RuntimeAcceptance acceptance, VerifiedKeycloakImageEvidence evidence, RuntimeImageApproval approval,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (approval is null || evidence is null || approval.Image is null || evidence.Mode != KeycloakRecipeMode.Security
                || approval.Image.ManifestDigest != evidence.Image.ManifestDigest
                || approval.Image.ConfigDigest != evidence.Image.ConfigDigest || approval.Image.Platform != evidence.Image.Platform
                || approval.Image.DiffIds.IsDefault || !approval.Image.DiffIds.SequenceEqual(evidence.Image.DiffIds))
                throw RuntimeDenial();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stop.CancelAfter(TimeSpan.FromSeconds(300));
            using var plan = await ReopenRuntimeAsync(directory, approval.ResolutionDigest, trust, acceptance,
                stop.Token).ConfigureAwait(false);
            if (plan.Resolution!.State.PreviousReceiptDigest != acceptance.Previous)
                throw RuntimeAcceptance.Conflict();
            if (plan.Digest != evidence.PlanDigest || plan.RecipeDigest != evidence.RecipeDigest
                || plan.PolicyDigest != evidence.PolicyDigest || plan.Platform != evidence.Image.Platform)
                throw RuntimeDenial();
            var bytes = plan.Resolution.Write(plan.Digest, plan.PolicyDigest);
            acceptance.Commit(plan.Recipe, bytes, stop.Token);
            return approval.ResolutionDigest;
        }
        catch (Exception ex)
        {
            throw RuntimeFailure(ex, KeycloakSafePhase.Capture);
        }
    }
}
