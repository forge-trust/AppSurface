using System.Collections.Immutable;
using System.Text.Json;
using ForgeTrust.AppSurface.Core.Embedded;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>
/// One host decision to create or advance a protected application, profile and platform journal.
/// Keep the directory and expected head outside the artifact store. Only the trusted host may write them.
/// </summary>
/// <remarks>
/// Use a local Unix filesystem with atomic hard links. Each accepted receipt occupies its predecessor's
/// unique slot. Retain the returned digest independently so deleting or reverting history fails closed.
/// The caller controls access, backups and durability. Never infer first use from an empty directory.
/// </remarks>
public sealed class RuntimeAcceptance
{
    private readonly string directory;
    private readonly string profile;
    private readonly string platform;
    internal string Scope { get; }
    internal string? Previous { get; }

    private RuntimeAcceptance(string protectedRoot, string application, string profile, string platform, string? previous)
    {
        RuntimeUpdatePolicy.RequireJsonSupport();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(application);
            ArgumentException.ThrowIfNullOrWhiteSpace(profile);
            _ = RuntimeUpdatePolicy.Architecture(platform);
            Scope = KeycloakSecurity.Hash(JsonSerializer.SerializeToUtf8Bytes(new { application, profile, platform }));
            directory = PathUtils.PathUnder(protectedRoot, Scope);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw KeycloakDiagnostics.Failure(KeycloakFailureCode.Invalid, KeycloakSafePhase.Validation,
                RuntimeUpdatePolicy.Template, KeycloakEffectState.None,
                "Supply a valid protected directory, application, runtime profile and Linux platform.");
        }
        this.profile = profile;
        this.platform = platform;
        Previous = previous;
    }

    /// <summary>Attest explicit first use for one new scope. An existing journal rejects this decision.</summary>
    public static RuntimeAcceptance FirstUse(string protectedRoot, string application, string profile, string platform) =>
        new(protectedRoot, application, profile, platform, null);

    /// <summary>Require a complete chain ending at the independently protected lowercase resolution SHA-256.</summary>
    public static RuntimeAcceptance Resume(string protectedRoot, string application, string profile, string platform,
        string expectedReceiptDigest) =>
        new(protectedRoot, application, profile, platform, RuntimeUpdatePolicy.Digest(expectedReceiptDigest)
            ? expectedReceiptDigest : throw Conflict());

    /// <summary>Verify every receipt from genesis to the pinned head and derive floors only from that head.</summary>
    internal ImmutableDictionary<string, string> Read(KeycloakSecurityRecipe seed, CancellationToken token,
        string? requiredAncestor = null, int appendBytes = 0)
    {
        token.ThrowIfCancellationRequested();
        if (platform != seed.SourceImage.Platform
            || profile != seed.Operations.OfType<KeycloakOperation.RuntimeProfileOperation>().Single().Profile.Id)
            throw Conflict();

        try
        {
            OciLayout.RequireNoLinks(directory);
            string? digest = null;
            var floors = ImmutableDictionary<string, string>.Empty;
            var found = requiredAncestor is null;
            long total = 0;
            for (var count = 0; ; count++)
            {
                token.ThrowIfCancellationRequested();
                var slot = Slot(digest);
                OciLayout.RequireNoLinks(slot);
                if (digest == Previous)
                {
                    if (!found || Path.Exists(slot) || digest is null && Directory.Exists(directory)
                        && Directory.EnumerateFileSystemEntries(directory).Any())
                        throw Conflict();
                    if (appendBytes > 0)
                        RequireCapacity(count + 1, total + appendBytes);
                    return floors;
                }

                var bytes = ReadReceipt(slot, token);
                total += bytes.Length;
                RequireCapacity(count + 1, total);
                floors = ReadVersions(bytes, digest, floors);
                digest = KeycloakSecurity.Hash(bytes);
                found |= digest == requiredAncestor;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw Conflict();
        }
    }

    /// <summary>Apply identical bounds to existing history and the proposed append before committing it.</summary>
    internal static void RequireCapacity(int count, long bytes)
    {
        if (count > 65_535 || bytes > 1L << 30)
            throw Conflict();
    }

    private ImmutableDictionary<string, string> ReadVersions(byte[] bytes, string? digest,
        ImmutableDictionary<string, string> floors)
    {
        using var document = JsonDocument.Parse(bytes);
        var receipt = document.RootElement;
        if (receipt.GetString("scope") != Scope || receipt.GetString("platform") != platform
            || receipt.GetProperty("previousReceiptDigest").GetString() != digest)
            throw Conflict();
        var versions = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var package in receipt.GetProperty("packages").EnumerateArray())
        {
            var name = package.GetString("name");
            var version = package.GetString("resolvedVersion");
            if (package.GetProperty("previousVersion").GetString() != floors.GetValueOrDefault(name)
                || !AlpinePackageSelection.ValidVersion(version) || !versions.TryAdd(name, version))
                throw Conflict();
        }
        if (!versions.Keys.Order(StringComparer.Ordinal).SequenceEqual(RuntimeUpdatePolicy.Names))
            throw Conflict();
        return versions.ToImmutable();
    }

    /// <summary>Read one bounded receipt, rejecting growth, truncation and linked inputs.</summary>
    internal static byte[] ReadReceipt(string file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        OciLayout.RequireNoLinks(file);
        using var stream = File.OpenRead(file);
        if (stream.Length is <= 0 or > ReceiptLimit)
            throw new InvalidDataException();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException();
        return bytes;
    }

    internal const int ReceiptLimit = 8 * 1024 * 1024;

    /// <summary>Commit exactly one independently accepted successor. No head pointer can race the atomic link.</summary>
    internal void Commit(KeycloakSecurityRecipe recipe, byte[] receipt, CancellationToken token)
    {
        Read(recipe, token, appendBytes: receipt.Length);
        var destination = Slot(Previous);
        var root = Path.GetDirectoryName(directory)!;
        Directory.CreateDirectory(directory);
        var staged = PathUtils.PathUnder(root, ".accept-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(receipt);
                file.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            AtomicFilePublication.Publish(staged, destination);
        }
        catch (IOException) when (Path.Exists(destination))
        {
            throw Conflict();
        }
        finally
        {
            try { File.Delete(staged); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private string Slot(string? digest) => PathUtils.PathUnder(directory, (digest ?? "first") + ".json");

    internal static KeycloakSecurityException Conflict() => KeycloakDiagnostics.Failure(KeycloakFailureCode.Conflict,
        KeycloakSafePhase.Acquisition, RuntimeUpdatePolicy.Template, KeycloakEffectState.None,
        "Restore the complete protected receipt history and retry from the current application, profile and platform head.");
}

/// <summary>
/// Independent host decision for a single resolution and exact inspected image. Supply this from the
/// approval system after checking the image, scans and launch. Inspection alone never advances the journal.
/// </summary>
public sealed record RuntimeImageApproval(string ResolutionDigest, KeycloakInspectionImage Image);

/// <summary>
/// Separate host authorization to rebuild an accepted ancestor under current trust. Bind the exact current
/// and target receipt digests. This operation cannot change the accepted head or its version floors.
/// </summary>
public sealed record RuntimeRollbackApproval(string CurrentReceiptDigest, string TargetReceiptDigest);
