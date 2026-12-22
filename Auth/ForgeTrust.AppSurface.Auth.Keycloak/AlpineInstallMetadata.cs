using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using static ForgeTrust.AppSurface.Auth.Keycloak.KeycloakSecurity;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>
/// Verifies the non-payload writes made by the offline Alpine 3.24 install and account creation.
/// A different package manager layout or account migration needs a separately reviewed profile.
/// </summary>
internal static class AlpineInstallMetadata
{
    private const string Scripts = "lib/apk/db/scripts.tar.gz";
    private const string Triggers = "lib/apk/db/triggers";
    private const string World = "etc/apk/world";
    private const string Log = "var/log/apk.log";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>Complete set of generated regular files to retain under the existing OCI payload budgets.</summary>
    internal static readonly ImmutableArray<string> Paths =
    [
        RuntimeUpdatePolicy.Installed, Scripts, Triggers, World, Log,
        "etc/passwd", "etc/group", "etc/shadow", "etc/passwd-", "etc/group-", "etc/shadow-"
    ];

    /// <summary>
    /// Check file metadata, APK bookkeeping, signed scripts and account deltas. Return only superseded
    /// files owned by a selected package in the authenticated base. The caller must verify their absence.
    /// </summary>
    internal static HashSet<string> Verify(IReadOnlyDictionary<string, ObservedFile> original,
        IReadOnlyDictionary<string, ObservedFile> files, IReadOnlyDictionary<string, AlpinePackage> prior,
        IReadOnlyDictionary<string, AlpinePackage> installed, IReadOnlyDictionary<string, AlpineRepository.VerifiedPackage> packages,
        KeycloakResourceLimits limits, CancellationToken token)
    {
        foreach (var path in Paths)
        {
            var source = path.EndsWith('-') ? path[..^1] : path;
            Require(original.GetValueOrDefault(source) is { Type: "file", TargetedPayload: not null } before
                && files.GetValueOrDefault(path) is { Type: "file", TargetedPayload: not null } after
                && before.Mode == after.Mode && before.Uid == after.Uid && before.Gid == after.Gid,
                "Alpine installation metadata file differs.");
        }

        AlpineScripts.Verify(Before(Scripts), After(Scripts), Before(Triggers), After(Triggers), prior, installed, packages, limits, token);
        var world = Text(World).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .ToDictionary(x => x.Split(['=', '>', '<', '~'], 2)[0], StringComparer.Ordinal);
        foreach (var name in packages.Keys)
            world[name] = name + "><" + installed[name].Checksum;
        Expect(World, string.Concat(world.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Value + "\n")));

        var database = Utf8.GetString(After(RuntimeUpdatePolicy.Installed));
        var retired = VerifyRecords(Text(RuntimeUpdatePolicy.Installed), database, packages, original);
        var installedBytes = database.Split('\n').Where(line => line.StartsWith("I:", StringComparison.Ordinal))
            .Sum(line => long.TryParse(line.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)
                ? bytes : throw new InvalidDataException("Invalid installed Alpine size."));
        var day = VerifyLog(Before(Log), After(Log), prior, installed, packages, retired, installedBytes);
        VerifyAccounts(original, packages["busybox"], prior["busybox"].Version != installed["busybox"].Version, day, Expect);
        return retired;

        byte[] Before(string path) => original[path].TargetedPayload!;
        byte[] After(string path) => files[path].TargetedPayload!;
        string Text(string path) => Utf8.GetString(Before(path));
        void Expect(string path, string expected) =>
            Require(After(path).AsSpan().SequenceEqual(Utf8.GetBytes(expected)), "Unexpected Alpine installation metadata.");
    }

    private static void VerifyAccounts(IReadOnlyDictionary<string, ObservedFile> original, AlpineRepository.VerifiedPackage busybox,
        bool upgrade, string day, Action<string, string> Expect)
    {
        var passwd = Utf8.GetString(original["etc/passwd"].TargetedPayload!);
        var group = Utf8.GetString(original["etc/group"].TargetedPayload!);
        var shadow = Utf8.GetString(original["etc/shadow"].TargetedPayload!);
        const string root = "root:x:0:root\n";
        Require(group.StartsWith(root, StringComparison.Ordinal) && !passwd.Split('\n').Any(line =>
            line.StartsWith("keycloak:", StringComparison.Ordinal) || line.Split(':') is [_, _, "1000", ..]),
            "Unsupported base account layout.");
        // BusyBox creates this locked system account on upgrade before the image adds Keycloak.
        if (upgrade
            && busybox.Scripts.TryGetValue(".post-upgrade", out var script)
            && Utf8.GetString(script.Bytes).Contains("addgroup -S klogd", StringComparison.Ordinal)
            && !passwd.Contains("\nklogd:", StringComparison.Ordinal))
        {
            passwd += "klogd:x:100:101:klogd:/dev/null:/sbin/nologin\n";
            group += "klogd:x:101:klogd\n";
            shadow += $"klogd:!:{day}:0:99999:7:::\n";
        }
        Expect("etc/passwd-", passwd);
        Expect("etc/group-", group);
        Expect("etc/shadow-", shadow);
        Expect("etc/passwd", passwd + "keycloak:x:1000:0::/opt/keycloak:/sbin/nologin\n");
        Expect("etc/group", "root:x:0:root,keycloak\n" + group[root.Length..]);
        Expect("etc/shadow", shadow + $"keycloak:!:{day}:0:99999:7:::\n");
    }

    private static HashSet<string> VerifyRecords(string before, string after,
        IReadOnlyDictionary<string, AlpineRepository.VerifiedPackage> packages, IReadOnlyDictionary<string, ObservedFile> baseline)
    {
        var original = Records(before);
        var expected = new StringBuilder();
        var retired = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, record) in original)
        {
            expected.Append(packages.GetValueOrDefault(name)?.InstalledRecord ?? record).Append("\n\n");
            if (!packages.TryGetValue(name, out var package))
                continue;

            var signed = package.Files.Select(x => x.Path).ToHashSet(StringComparer.Ordinal);
            var owned = Owned(record);
            Require(signed.All(path => !baseline.ContainsKey(path) || owned.Contains(path)),
                "Alpine package would replace a path it did not own.");
            owned.ExceptWith(signed);
            retired.UnionWith(owned);
        }
        Require(after == expected.ToString(), "Installed Alpine package record differs.");
        return retired;

        static Dictionary<string, string> Records(string database) =>
            database.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).ToDictionary(
                record => record.Split('\n').Single(line => line.StartsWith("P:", StringComparison.Ordinal))[2..], StringComparer.Ordinal);

        static HashSet<string> Owned(string record)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            string? directory = null;
            foreach (var line in record.Split('\n'))
            {
                if (line.StartsWith("F:", StringComparison.Ordinal))
                    directory = OciReader.SafePath(line[2..]);
                if (line.StartsWith("R:", StringComparison.Ordinal))
                    Require(directory is not null && !line.Contains('/') && result.Add(OciReader.SafePath(directory + "/" + line[2..])),
                        "Invalid Alpine package path record.");
            }
            return result;
        }
    }

    /// <summary>
    /// Check the append-only APK log against the pinned command, upgrades, retired paths and script sequence.
    /// Return the UTC day for shadow fields only. Acquisition and receipt clocks are independent.
    /// </summary>
    internal static string VerifyLog(byte[] before, byte[] after, IReadOnlyDictionary<string, AlpinePackage> prior,
        IReadOnlyDictionary<string, AlpinePackage> installed, IReadOnlyDictionary<string, AlpineRepository.VerifiedPackage> packages,
        IEnumerable<string> retired, long installedBytes)
    {
        Require(after.AsSpan().StartsWith(before) && prior.ContainsKey("apk-tools") && packages.Keys.All(prior.ContainsKey),
            "Unsupported Alpine upgrade baseline.");
        var lines = Utf8.GetString(after.AsSpan(before.Length)).Split('\n');
        var arguments = packages.Keys.Select(name => "/tmp/appsurface-apks/" + name + ".apk").Order(StringComparer.Ordinal);
        var prefix = "Running `apk --no-network --no-cache --repositories-file /dev/null add " + string.Join(' ', arguments) + "` at ";
        var tools = prior["apk-tools"];
        Require(lines.Length >= 5 && lines[0] == "" && lines[1].Length == prefix.Length + 19
            && lines[1].StartsWith(prefix, StringComparison.Ordinal)
            && lines[2] == $"apk-tools {tools.Version}, compiled for {tools.Architecture}.", "Unexpected Alpine install command.");
        Require(DateTimeOffset.TryParseExact(lines[1][prefix.Length..], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var stamp), "Invalid Alpine install time.");
        string[] order = ["busybox", "busybox-binsh", "zlib", "libcrypto3", "libssl3", "ssl_client"];
        var upgrades = order.Where(name => prior[name].Version != installed[name].Version).ToArray();
        var position = 3;
        for (int i = 0; i < upgrades.Length; i++)
        {
            var name = upgrades[i];
            var version = installed[name].Version;
            Match($"({i + 1}/{upgrades.Length}) Upgrading {name} ({prior[name].Version} -> {version})");
            if (packages[name].Scripts.ContainsKey(".post-upgrade"))
                Match($"  Executing {name}-{version}.post-upgrade");
        }
        var changed = upgrades.SelectMany(name => packages[name].Files).Select(file => file.Path).Concat(retired);
        if (BusyboxTriggered(packages["busybox"], upgrades.Contains("busybox"), changed))
            Match($"Executing busybox-{installed["busybox"].Version}.trigger");
        Match(FormattableString.Invariant($"OK: {installedBytes / 1048576d:F1} MiB in {installed.Count} packages"));
        Require(position == lines.Length - 1 && lines[^1] == "", "Unexpected Alpine transaction result.");
        return (stamp.ToUnixTimeSeconds() / 86400).ToString(CultureInfo.InvariantCulture);

        void Match(string line) => Require(position < lines.Length && lines[position++] == line, "Unexpected Alpine transaction.");
    }

    // apk-tools 3.0.9 checks all directories for a newly installed trigger owner and only
    // modified directories for a retained owner. In this profile BusyBox always owns /bin.
    private static bool BusyboxTriggered(AlpineRepository.VerifiedPackage busybox, bool upgraded, IEnumerable<string> changed)
    {
        if (!busybox.Scripts.ContainsKey(".trigger"))
            return false;
        var patterns = (busybox.Triggers ?? "").Split(' ').ToHashSet(StringComparer.Ordinal);
        Require(patterns.All(p => p is "/bin" or "/usr/bin" or "/sbin" or "/usr/sbin" or "/lib/modules/*" or "/usr/lib/modules/*"),
            "Unsupported BusyBox trigger patterns.");
        if (upgraded)
            return true;
        foreach (var path in changed)
        {
            var directory = "/" + OciReader.Parent(path);
            // FNM_PATHNAME lets the final '*' match exactly one directory component.
            if (patterns.Contains(directory) || patterns.Contains(OciReader.Parent(directory) + "/*"))
                return true;
        }
        return false;
    }
}
