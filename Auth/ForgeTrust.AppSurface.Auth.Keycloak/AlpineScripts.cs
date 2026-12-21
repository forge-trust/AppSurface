using System.Text;
using static ForgeTrust.AppSurface.Auth.Keycloak.KeycloakSecurity;
using static ForgeTrust.AppSurface.Auth.Keycloak.AlpineRepository;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Bind the installed script and trigger databases to the pinned base and signed APK controls.</summary>
internal static class AlpineScripts
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>Only these leading-dot lifecycle scripts may be installed from a control member.</summary>
    internal static bool IsControlScript(string name) => name is ".pre-install" or ".post-install" or ".pre-upgrade"
        or ".post-upgrade" or ".pre-deinstall" or ".post-deinstall" or ".trigger";

    /// <summary>
    /// Retain every unchanged package's scripts and triggers. Substitute only the six reverified controls,
    /// checking package identity, bytes, mode and ownership without executing or extracting any scripts.
    /// </summary>
    internal static void Verify(byte[] beforeScripts, byte[] afterScripts, byte[] beforeTriggers, byte[] afterTriggers,
        IReadOnlyDictionary<string, AlpinePackage> baseline, IReadOnlyDictionary<string, AlpinePackage> installed,
        IReadOnlyDictionary<string, VerifiedPackage> packages, KeycloakResourceLimits limits, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var expected = ScriptArchive(beforeScripts, limits, token);
        var actual = ScriptArchive(afterScripts, limits, token);
        var expectedTriggers = ReadTriggers(beforeTriggers, baseline);
        var actualTriggers = ReadTriggers(afterTriggers, installed);
        Require(baseline.Count == installed.Count && baseline.Keys.All(installed.ContainsKey), "Alpine package set differs.");
        foreach (var (name, control) in packages)
        {
            token.ThrowIfCancellationRequested();
            Require(installed.TryGetValue(name, out var package) && package.Checksum == control.Checksum,
                "Alpine script control identity differs.");
            var old = baseline[name];
            var priorPrefix = Prefix(old);
            var prefix = Prefix(package!);
            var names = expected.Keys.Where(x => x.StartsWith(priorPrefix + ".", StringComparison.Ordinal)).ToArray();
            if (old.Checksum == control.Checksum)
            {
                Require(prefix == priorPrefix && names.Length == control.Scripts.Count
                    && control.Scripts.All(pair => Matches(expected, prefix + pair.Key, pair.Value))
                    && expectedTriggers.GetValueOrDefault(old.Checksum) == control.Triggers,
                    "Unchanged Alpine scripts differ from verified controls.");
                continue;
            }
            foreach (var key in names)
                expected.Remove(key);
            foreach (var (kind, script) in control.Scripts)
                Require(IsControlScript(kind) && expected.TryAdd(prefix + kind, script), "Unexpected or duplicate Alpine script.");
            expectedTriggers.Remove(old.Checksum);
            if (control.Triggers is { } triggers)
                Require(expectedTriggers.TryAdd(control.Checksum, triggers), "Duplicate Alpine trigger identity.");
        }

        Require(actual.Count == expected.Count && expected.All(pair => Matches(actual, pair.Key, pair.Value)),
            "Installed scripts differ from the verified Alpine transition.");
        Require(actualTriggers.Count == expectedTriggers.Count
            && expectedTriggers.All(pair => actualTriggers.GetValueOrDefault(pair.Key) == pair.Value),
            "Installed Alpine trigger database differs.");
    }

    private static bool Matches(Dictionary<string, Script> scripts, string name, Script expected) =>
        scripts.TryGetValue(name, out var actual) && actual.Mode == expected.Mode && actual.Uid == expected.Uid
        && actual.Gid == expected.Gid && actual.Bytes.AsSpan().SequenceEqual(expected.Bytes);

    // apk-tools uses the same 20-byte control identity in hexadecimal in scripts.tar.gz and Base64 in triggers.
    private static string Prefix(AlpinePackage package)
    {
        Span<byte> identity = stackalloc byte[20];
        var checksum = package.Checksum;
        Require(checksum.StartsWith("Q1", StringComparison.Ordinal)
            && Convert.TryFromBase64String(checksum[2..], identity, out var count) && count == identity.Length
            && Convert.ToBase64String(identity) == checksum[2..], "Invalid Alpine script identity.");
        return package.Name + "-" + package.Version + ".X1" + Convert.ToHexStringLower(identity);
    }

    private static Dictionary<string, string> ReadTriggers(byte[] bytes, IReadOnlyDictionary<string, AlpinePackage> inventory)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (bytes.Length == 0)
            return result;
        var known = inventory.Values.Select(x => x.Checksum).ToHashSet(StringComparer.Ordinal);
        var text = Utf8.GetString(bytes);
        Require(text[^1] == '\n' && !text.Contains('\r') && !text.Contains('\0'), "Invalid Alpine trigger text.");
        foreach (var line in text[..^1].Split('\n'))
        {
            var split = line.IndexOf(' ');
            Require(split > 0 && split < line.Length - 1 && known.Contains(line[..split])
                && result.TryAdd(line[..split], line[(split + 1)..]), "Unexpected or duplicate Alpine trigger.");
        }
        return result;
    }
}
