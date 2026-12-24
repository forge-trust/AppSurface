using System.Security.Cryptography;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.RepositoryTooling;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Shares verified public package contents between managed macOS package checks.</summary>
/// <remarks>
/// Only the validator reads this store. NuGet always gets the checkout's own writable package directory.
/// Each transfer is a new copy-on-write snapshot verified against the receiving binary's embedded pins.
/// A cache miss leaves the original NuGet restore and its source policy in charge.
/// </remarks>
internal sealed class SharedValidationCache
{
    // Exact checked-in public-only configuration. A different source policy requires a new review.
    private const string GateConfig = "AEC93B5637AB6D62470979A008990A4A336A287AB83A3F2541849AE735674055";

    private readonly string _repository;
    private readonly string _packages;
    private readonly string _store;
    private readonly IReadOnlyList<Pin> _pins;

    /// <summary>One reviewed NuGet.org extraction and a solution lockfile that must still select it.</summary>
    /// <param name="Id">Lowercase external package ID.</param>
    /// <param name="Version">Exact normalized version.</param>
    /// <param name="Digest">SHA-256 of the complete extracted tree, including the archive and NuGet metadata.</param>
    /// <param name="LockFile">Checkout-relative path to the lock that binds the NuGet content hash.</param>
    internal sealed record Pin(string Id, string Version, string Digest, string LockFile);

    /// <summary>Constructs a cache with explicit roots so tests never access the user's store.</summary>
    /// <param name="repository">Physical checkout containing the locks.</param>
    /// <param name="packages">Existing, private package-gate restore root.</param>
    /// <param name="store">Dedicated per-user directory, separate from every NuGet package root.</param>
    /// <param name="pins">Reviewed versions compiled into the validator.</param>
    internal SharedValidationCache(string repository, string packages, string store, IReadOnlyList<Pin> pins)
    {
        _repository = repository;
        _packages = packages;
        _store = store;
        _pins = pins;
    }

    /// <summary>Restricts sharing to the managed package gate on macOS, outside CI and explicit output.</summary>
    /// <param name="settings">The package producer's input and private restore path.</param>
    /// <returns>Null disables sharing, including when the public-only source configuration changes.</returns>
    internal static SharedValidationCache? ForManagedRun(RepositoryCheckSettings settings)
    {
        if (!OperatingSystem.IsMacOS() || settings.PackageRestoreCache is not { } cache ||
            Environment.GetEnvironmentVariable("CI") is not null ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") is not null)
            return null;

        var repository = settings.RepositoryRoot;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(home) ||
            cache != PathUtils.PathUnder(repository, RepositoryEvidenceOutputLayout.LocalManagedDirectory,
                RepositoryPackageProjectPaths.LocalEvidenceScratchName, "package-restore"))
            return null;

        try
        {
            using var config = LocalEvidenceInputFile.Open(PathUtils.PathUnder(repository, "NuGet.package-gate.config"), out _);
            if (config.Length > 4096 || Convert.ToHexString(SHA256.HashData(config)) != GateConfig) return null;
            return new SharedValidationCache(repository, cache,
                PathUtils.PathUnder(home, ".dotnet", "ForgeTrust.AppSurface", "validation-packages-v1"), ReadPins());
        }
        catch (Exception error) when (Miss(error))
        {
            return null;
        }
    }

    /// <summary>Reads the reviewed catalog from the assembly. No checkout or cache file can add a pin.</summary>
    internal static IReadOnlyList<Pin> ReadPins()
    {
        using var stream = typeof(SharedValidationCache).Assembly.GetManifestResourceStream("AppSurface.PublicPackages.v1");
        if (stream is null) return [];
        using var reader = new StreamReader(stream);
        var pins = new List<Pin>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Split(' ') is not [var id, var version, var digest, var file] ||
                id.StartsWith("forgetrust.", StringComparison.OrdinalIgnoreCase) ||
                !Segment(id) || !Segment(version) || digest.Length != 64 || !digest.All(char.IsAsciiHexDigit) ||
                Path.GetFileName(file) != "packages.lock.json") return [];
            pins.Add(new Pin(id, version, digest, file));
        }
        return pins;

        static bool Segment(string value) => value.Length > 0 && char.IsAsciiLetterOrDigit(value[0]) &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
    }

    /// <summary>Seeds only missing versions before the first package command, under the existing worktree lock.</summary>
    /// <param name="token">Cancels staging without publishing an incomplete package.</param>
    internal int Seed(CancellationToken token) => Transfer(publish: false, token);

    /// <summary>Offers approved versions after successful package and proof checks. Existing entries are immutable.</summary>
    /// <param name="token">Cancels staging without publishing an incomplete package.</param>
    internal int Publish(CancellationToken token) => Transfer(publish: true, token);

    private int Transfer(bool publish, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) return 0;
        var count = 0;
        foreach (var pin in _pins)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var local = PathUtils.PathUnder(_packages, pin.Id, pin.Version);
                var shared = PathUtils.PathUnder(_store, pin.Digest);
                var (source, destination) = publish ? (local, shared) : (shared, local);
                if (Path.Exists(destination) || !Directory.Exists(source)) continue;
                var file = PathUtils.PathUnder(_repository, pin.LockFile);
                if (PackageSnapshotClone.TryCreate(source, destination, _store, pin.Digest,
                    staged => MatchesLock(file, staged, pin), token))
                    count++;
            }
            catch (Exception error) when (Miss(error))
            {
                // A partial, inaccessible or incompatible cache is optional. Never repair another writer's files.
            }
        }
        return count;
    }

    private static bool MatchesLock(string file, string staged, Pin pin)
    {
        using var metadata = ReadJson(PathUtils.PathUnder(staged, ".nupkg.metadata"), 4096);
        if (metadata.RootElement.GetProperty("source").GetString() != "https://api.nuget.org/v3/index.json")
            return false;
        var hash = metadata.RootElement.GetProperty("contentHash").GetString();
        if (string.IsNullOrWhiteSpace(hash)) return false;
        using var document = ReadJson(file, 8 * 1024 * 1024);
        var found = false;
        foreach (var target in document.RootElement.GetProperty("dependencies").EnumerateObject())
            foreach (var dependency in target.Value.EnumerateObject())
            {
                if (!dependency.Name.Equals(pin.Id, StringComparison.OrdinalIgnoreCase) ||
                    !dependency.Value.TryGetProperty("resolved", out var version) || version.GetString() != pin.Version)
                    continue;
                if (dependency.Value.GetProperty("contentHash").GetString() != hash) return false;
                found = true;
            }
        return found;
    }

    private static JsonDocument ReadJson(string file, int maximum)
    {
        using var input = LocalEvidenceInputFile.Open(file, out _);
        if (input.Length > maximum) throw new InvalidDataException("Oversized package cache input.");
        return JsonDocument.Parse(input);
    }

    private static bool Miss(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or
        NotSupportedException or ArgumentException or EntryPointNotFoundException;
}
