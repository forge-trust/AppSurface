namespace ForgeTrust.AppSurface.Auth.Keycloak;

public static partial class KeycloakSecurity
{
    /// <summary>
    /// Check the complete installed set against the pinned base plus the selected APKs. Re-read payloads
    /// from the sealed inputs so an installed database alone cannot attest file contents or ownership.
    /// </summary>
    internal static void InspectAlpine(RuntimePackageResolution resolution, ObservedOciImage baseline,
        ObservedOciImage image, string inputs, List<KeycloakObservedCheck> checks, CancellationToken token)
    {
        Require(image.Platform == baseline.Platform && image.DiffIds.AsSpan().StartsWith(baseline.DiffIds.AsSpan()),
            "Alpine image does not retain the verified base.");
        var database = Target(image, RuntimeUpdatePolicy.Installed);
        var actual = new Dictionary<string, AlpinePackage>(StringComparer.Ordinal);
        foreach (var record in AlpineRepository.Inventory(database, true, token))
            Require(actual.TryAdd(record.Name, record), "Duplicate installed Alpine package.");
        Require(actual.Count == resolution.Inventory.Length, "Unexpected installed Alpine package count.");
        foreach (var expected in resolution.Inventory)
        {
            Require(actual.TryGetValue(expected.Name, out var installed)
                && installed.Size == expected.Size && installed.Version == expected.Version && installed.Architecture == expected.Architecture
                && installed.Origin == expected.Origin && installed.Checksum == expected.Checksum
                && installed.Dependencies.Order(StringComparer.Ordinal).SequenceEqual(expected.Dependencies.Order(StringComparer.Ordinal))
                && installed.Provides.Order(StringComparer.Ordinal).SequenceEqual(expected.Provides.Order(StringComparer.Ordinal)),
                "Installed Alpine package differs from verified inventory.");
            checks.Add(new("package:" + expected.Name + ":" + expected.Architecture, expected.Version, installed!.Version));
        }

        var original = baseline.Entries.ToDictionary(x => x.Path, StringComparer.Ordinal);
        var files = image.Entries.ToDictionary(x => x.Path, StringComparer.Ordinal);
        var packages = new Dictionary<string, AlpineRepository.VerifiedPackage>(StringComparer.Ordinal);
        var key = Target(baseline, "etc/apk/keys/" + resolution.Update.SigningKeyName);
        foreach (var package in Profile(resolution.Recipe).RequiredPackages)
        {
            var bytes = File.ReadAllBytes(Material(inputs, package.MaterialId!));
            Require(Hash(bytes) == package.Sha256, "Retained APK differs.");
            var payloads = AlpineRepository.Package(bytes, actual[package.Name], key, resolution.Update,
                resolution.Recipe.ResourceLimits, token);
            packages.Add(package.Name, payloads);
        }

        var retained = Target(baseline, RuntimeUpdatePolicy.Installed);
        var prior = AlpineRepository.Inventory(retained, true, token).ToDictionary(x => x.Name, StringComparer.Ordinal);
        var retired = AlpineInstallMetadata.Verify(original, files, prior, actual, packages, resolution.Recipe.ResourceLimits, token);
        VerifyAlpineTree(original, files, packages.Values, retired, checks, token);

        Require(files.GetValueOrDefault("opt/keycloak") is { Type: "directory", Uid: 1000, Gid: 0 }
            && files.GetValueOrDefault("opt") is { Type: "directory" }
            && files.GetValueOrDefault("etc/ssl/certs/ca-certificates.crt") is { Type: "file", Length: > 0 }
            && files.GetValueOrDefault("usr/lib/jvm/java-21-amazon-corretto/lib/security/cacerts") is { Type: "file", Length: > 0 }
            && !files.ContainsKey("usr/bin/curl") && !files.ContainsKey("usr/bin/pebble"), "Alpine runtime facts differ.");
        checks.Add(new("runtime:installed-inventory", Hash(database), Hash(database)));
    }

    // Inspection has already compared the application tree with the sealed, materialized context.
    // Everything else, including parent directories and links, must have exactly one explanation.
    private static void VerifyAlpineTree(Dictionary<string, ObservedFile> original, Dictionary<string, ObservedFile> files,
        IEnumerable<AlpineRepository.VerifiedPackage> packages, HashSet<string> retired,
        List<KeycloakObservedCheck> checks, CancellationToken token)
    {
        var changed = AlpineInstallMetadata.Paths.ToHashSet(StringComparer.Ordinal);
        foreach (var file in packages.SelectMany(p => p.Files))
        {
            Require(!Application(file.Path) && changed.Add(file.Path) && files.TryGetValue(file.Path, out var entry)
                && entry.Mode == file.Mode && entry.Uid == file.Uid && entry.Gid == file.Gid
                && (file.Link is null ? entry.Type == "file" && entry.Sha256 == "sha256:" + file.Sha256
                    : entry.Type == "symlink" && entry.Length == 0 && entry.LinkTarget == file.Link), "Alpine package payload differs.");
            checks.Add(new("payload:" + file.Path, file.Link ?? "sha256:" + file.Sha256, files[file.Path].LinkTarget ?? files[file.Path].Sha256));
        }

        foreach (var path in retired)
            Require(original.GetValueOrDefault(path) is { Type: "file" or "symlink" }
                && !files.ContainsKey(path) && !Application(path) && changed.Add(path), "Retired Alpine payload differs.");
        foreach (var path in changed)
            foreach (var parent in OciReader.Ancestors(path))
                Require(original.GetValueOrDefault(parent)?.Type == "directory" && files.GetValueOrDefault(parent)?.Type == "directory",
                    "Alpine runtime path has a missing or linked ancestor.");

        foreach (var (path, before) in original)
        {
            token.ThrowIfCancellationRequested();
            if (Application(path) || changed.Contains(path))
                continue;
            Require(files.TryGetValue(path, out var after) && before.Type == after.Type && before.Length == after.Length
                && before.Sha256 == after.Sha256 && before.LinkTarget == after.LinkTarget && before.Mode == after.Mode
                && before.Uid == after.Uid && before.Gid == after.Gid, "Unapproved Alpine runtime change.");
        }
        foreach (var path in files.Keys)
        {
            token.ThrowIfCancellationRequested();
            Require(Application(path) || original.ContainsKey(path) || changed.Contains(path), "Unexpected Alpine runtime path.");
        }

        static bool Application(string path) => path == "opt/keycloak" || path.StartsWith("opt/keycloak/", StringComparison.Ordinal);
    }
}
