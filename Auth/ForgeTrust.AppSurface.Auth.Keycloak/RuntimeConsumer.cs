using System.Text.Json;
using System.Text.Json.Serialization;
using ForgeTrust.AppSurface.Core.Embedded;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>
/// Original authenticated HTTPS acquisition from an independent host service. The trusted service
/// records the exact URI, raw index SHA-256 and UTC fetch time once. Never pin a file by rereading it.
/// </summary>
public sealed class RuntimeAcquisitionReceipt
{
    internal sealed record Fields(string IndexUri, string SnapshotDigest, DateTimeOffset AcquiredUtc);
    internal Fields Value { get; }
    private RuntimeAcquisitionReceipt(Fields value)
    {
        Value = value;
    }

    /// <summary>
    /// Verify an external receipt against its separately authenticated SHA-256. The closed JSON fields
    /// are indexUri, snapshotDigest and acquiredUtc. Resolution checks origin, bytes and freshness.
    /// </summary>
    public static RuntimeAcquisitionReceipt Read(ReadOnlySpan<byte> bytes, string authenticatedSha256)
    {
        RuntimeUpdatePolicy.RequireJsonSupport();
        if (bytes.Length <= 16384 && KeycloakSecurity.Hash(bytes.ToArray()) == authenticatedSha256)
        {
            try
            {
                var value = JsonSerializer.Deserialize<Fields>(bytes, Options);
                if (value is not null)
                    return new(value);
            }
            catch (JsonException) { }
        }
        throw KeycloakDiagnostics.Failure(KeycloakFailureCode.ProvenanceRejected, KeycloakSafePhase.Acquisition,
            RuntimeUpdatePolicy.Template, KeycloakEffectState.None, "Supply the independently authenticated original acquisition receipt.");
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
}

/// <summary>
/// Verified preview for one scope. Keep it alive through capture. Disposal releases private HTTPS
/// downloads, never the host's bindings, retained objects or protected acceptance history.
/// </summary>
public sealed class RuntimePackageCandidate : IDisposable
{
    private string? scratch;
    internal RuntimePackageResolution Resolution { get; }
    internal RuntimeAcceptance Acceptance { get; }
    internal RuntimePackageCandidate(RuntimePackageResolution resolution, RuntimeAcceptance acceptance, string? scratch = null)
    {
        (Resolution, Acceptance, this.scratch) = (resolution, acceptance, scratch);
    }

    /// <summary>The exact candidate recipe. Only the candidate overload of CaptureAsync can seal it.</summary>
    public KeycloakSecurityRecipe Recipe => Resolution.Recipe;

    /// <summary>Serialize one path-free v1 preview. A successful preview conveys no image or release approval.</summary>
    public byte[] WritePreview() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        schemaVersion = 1,
        platform = Resolution.Update.Platform,
        policyDigest = KeycloakSecurity.Hash(Resolution.Update.Write()),
        snapshotDigest = Resolution.State.SnapshotDigest,
        outcome = "Accepted",
        packages = Resolution.PackageChanges(),
        failureCode = (string?)null
    });

    /// <summary>Remove this candidate's temporary downloads after all operations return.</summary>
    public void Dispose() => KeycloakSecurity.CleanOwned(Interlocked.Exchange(ref scratch, null));
}

public static partial class KeycloakSecurity
{
    /// <summary>
    /// Preview host-acquired inputs using the independently authenticated original receipt and protected
    /// acceptance head. Bind each selected APK and the index by stable material ID. No network or writes to the journal.
    /// </summary>
    public static async Task<RuntimePackageCandidate> ResolveRuntimePackagesAsync(KeycloakSecurityRecipe seed,
        KeycloakMaterialTrustPolicy trust, KeycloakCaptureInputs bindings, RuntimeUpdatePolicy update,
        RuntimeAcceptance acceptance, RuntimeAcquisitionReceipt receipt, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            AuthorizePolicy(seed, trust, update);
            using var stop = RuntimeDeadline(seed, cancellationToken);
            if (receipt is null || acceptance is null)
                throw RuntimeDenial();
            var value = receipt.Value;
            var state = new RuntimeUpdateState(value.IndexUri, value.SnapshotDigest, value.AcquiredUtc, acceptance.Previous is null,
                acceptance.Previous, acceptance.Read(seed, stop.Token), acceptance.Scope);
            var resolution = await ResolveRuntimePackagesAsync(seed, trust, bindings, update, state, stop.Token).ConfigureAwait(false);
            return new(resolution, acceptance);
        }
        catch (Exception ex)
        {
            throw RuntimeFailure(ex, KeycloakSafePhase.Acquisition);
        }
    }

    /// <summary>
    /// Acquire the approved raw index and only the selected packages over HTTPS with no redirects.
    /// Supply only the fixed local bindings. The system UTC clock timestamps the network response.
    /// Dispose the returned preview after capture to discard temporary downloads.
    /// </summary>
    public static async Task<RuntimePackageCandidate> AcquireRuntimePackagesAsync(KeycloakSecurityRecipe seed,
        KeycloakMaterialTrustPolicy trust, KeycloakCaptureInputs fixedBindings, RuntimeUpdatePolicy update,
        RuntimeAcceptance acceptance, CancellationToken cancellationToken = default)
    {
        using var download = new AlpineDownload();
        return await AcquireRuntimeCoreAsync(seed, trust, fixedBindings, update, acceptance, download, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Private transport seam for signed test snapshots. The public entry point always uses platform TLS.</summary>
    internal static async Task<RuntimePackageCandidate> AcquireRuntimeCoreAsync(KeycloakSecurityRecipe seed,
        KeycloakMaterialTrustPolicy trust, KeycloakCaptureInputs fixedBindings, RuntimeUpdatePolicy update,
        RuntimeAcceptance acceptance, AlpineDownload download, CancellationToken cancellationToken)
    {
        string? scratch = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            AuthorizePolicy(seed, trust, update);
            using var stop = RuntimeDeadline(seed, cancellationToken);
            var token = stop.Token;
            if (acceptance is null)
                throw RuntimeDenial();
            var floors = acceptance.Read(seed, token);
            using var disk = TemporaryDiskBudget.BeginInvocation();
            KeycloakRecipeValidation.Validate(fixedBindings);
            var rolling = RollingIds(seed);
            Require(fixedBindings.ReviewedRecipeId == update.SeedRecipeSha256
                && fixedBindings.LocalInputs.Select(x => x.MaterialId).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(seed.CapturedHostInputs.Except(rolling)), "Supply only the approved fixed bindings.");
            var baseline = await VerifySeedAsync(seed, trust, update,
                fixedBindings.LocalInputs.ToDictionary(x => x.MaterialId, StringComparer.Ordinal), token).ConfigureAwait(false);
            var root = PathUtils.PathUnder(PrivateTemporaryRoot(), "alpine-" + Guid.NewGuid().ToString("N"));
            if (OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException();
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            scratch = root;
            var bindings = fixedBindings with
            {
                LocalInputs = fixedBindings.LocalInputs.AddRange(seed.MaterialReferences.Where(x => rolling.Contains(x.Id))
                    .Select(x => new KeycloakLocalInputBinding(x.Id, PathUtils.PathUnder(root, x.Id), x.Sha256, x.MaxBytes)))
            };
            var local = bindings.LocalInputs.ToDictionary(x => x.MaterialId, StringComparer.Ordinal);
            var digest = await Fetch(RuntimeUpdatePolicy.IndexMaterialId, update.IndexUri, AlpineRepository.IndexLimit)
                .ConfigureAwait(false);
            var state = new RuntimeUpdateState(update.IndexUri, digest, DateTimeOffset.UtcNow,
                acceptance.Previous is null, acceptance.Previous, floors, acceptance.Scope);
            var resolution = await ResolveAlpineAsync(seed, update, state, bindings, baseline, id => local[id].LocalPath,
                token, item => Fetch(RuntimeUpdatePolicy.PackageMaterialId(item.Name),
                    update.Repository + item.Name + "-" + item.Version + ".apk", AlpineRepository.PackageLimit)).ConfigureAwait(false);
            Authorize(seed, trust, update, state);
            var candidate = new RuntimePackageCandidate(resolution, acceptance, scratch);
            scratch = null;
            return candidate;

            Task<string> Fetch(string id, string uri, int limit)
            {
                Uri approved;
                try { approved = VerifyAuthorizedUri(uri, trust); }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException) { throw RuntimeDenial(); }
                var file = local[id];
                return download.FetchAsync(approved, file.LocalPath,
                    Math.Min(limit, Math.Min(file.MaxBytes, seed.ResourceLimits.MaxMaterialBytes)), token);
            }
        }
        catch (Exception ex)
        {
            throw RuntimeFailure(ex, KeycloakSafePhase.Acquisition);
        }
        finally
        {
            CleanOwned(scratch);
        }
    }

    private static CancellationTokenSource RuntimeDeadline(KeycloakSecurityRecipe seed, CancellationToken token)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(TimeSpan.FromSeconds(seed.ResourceLimits.MaxOperationSeconds));
        return stop;
    }

    private static KeycloakSecurityException RuntimeDenial() => KeycloakDiagnostics.Failure(
        KeycloakFailureCode.ProvenanceRejected, KeycloakSafePhase.Acquisition, RuntimeUpdatePolicy.Template,
        KeycloakEffectState.None, "Verify the independent authority for this exact receipt, image and platform.");

    private static KeycloakSecurityException RuntimeFailure(Exception ex, KeycloakSafePhase phase) =>
        ex is FileNotFoundException or DirectoryNotFoundException or KeyNotFoundException
            ? KeycloakDiagnostics.Failure(KeycloakFailureCode.MaterialUnavailable, phase, RuntimeUpdatePolicy.Template,
                KeycloakEffectState.None, "Restore the exact retained resolution and digest-addressed materials.")
            : KeycloakDiagnostics.Map(ex, phase, RuntimeUpdatePolicy.Template, KeycloakEffectState.None);
}
