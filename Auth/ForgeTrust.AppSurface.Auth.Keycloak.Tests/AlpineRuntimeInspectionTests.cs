using System.Formats.Tar;
using System.Text;
using ForgeTrust.AppSurface.Auth.Keycloak.Tests.Tests;
using Layer = ForgeTrust.AppSurface.Auth.Keycloak.Tests.Tests.TinyImageFixture.Layer;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

public sealed partial class AlpineResolutionTests
{
    private const string RootPassword = "root:x:0:0:root:/root:/bin/sh\n";
    private const string RootGroup = "root:x:0:root\n";
    private const string RootShadow = "root:!::0:::::\n";

    /// <summary>Bind the installed script names, trigger, locked account and backup files to one signed upgrade.</summary>
    [Fact]
    public async Task SignedBusyboxUpgradeRequiresMatchingAccountAndScriptSequence()
    {
        using var fixture = new Candidate(repository, "arm64");
        fixture.Replace("1.37.0-r35", busyboxUpgrade: true);
        var candidate = await fixture.Resolve();
        using var plan = await KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, fixture.Path("snapshot"));
        var busybox = candidate.Inventory.Single(x => x.Name == "busybox");
        using var final = UpgradedImage();
        var evidence = await KeycloakSecurity.InspectCoreAsync(plan, final.InspectionImage, default, Command(final));
        Assert.Contains(evidence.Checks, x => x.Id == "runtime:installed-inventory");

        await Reject("etc/shadow", "klogd:!:20808:", "klogd:!:20807:");
        await Reject("etc/group-", "klogd:x:101:klogd\n", "");
        await Reject("etc/passwd-", "/dev/null", "/home/klogd");
        await Reject("var/log/apk.log", $"  Executing busybox-{busybox.Version}.post-upgrade\n", "");
        await Reject("var/log/apk.log", $"Executing busybox-{busybox.Version}.trigger\n", "");
        await Reject("var/log/apk.log", "OK: 1.0 MiB in 7 packages\n", "");
        await Reject("var/log/apk.log", $"\nExecuting busybox-{busybox.Version}.trigger\nOK: 1.0 MiB in 7 packages\n", "");
        await Reject("lib/apk/db/triggers", "/bin /sbin", "/usr/bin");

        TinyImageFixture UpgradedImage(Action<Dictionary<string, byte[]>>? change = null) =>
            FinalImage(candidate, "arm64", "", fixture.RuntimeLayers, files =>
            {
                AddBusyboxUpgrade(files, busybox);
                change?.Invoke(files);
            });

        async Task Reject(string path, string from, string to)
        {
            using var image = UpgradedImage(files => ReplaceText(files, path, from, to));
            await AssertRejectedBeforeProbe(plan, image);
        }
    }

    /// <summary>Retained BusyBox triggers depend on the modified directories, including removed files.</summary>
    [Theory]
    [InlineData("openssl", "usr/lib/libcrypto.so.3", null, false)]
    [InlineData("zlib", "usr/lib/libz.so.1", null, false)]
    [InlineData("zlib", "usr/bin/tool", null, true)]
    [InlineData("zlib", "usr/bin/sub/tool", null, false)]
    [InlineData("zlib", "usr/lib/modules/release/module", null, true)]
    [InlineData("zlib", "usr/lib/modules/release/sub/module", null, false)]
    [InlineData("zlib", "usr/lib/libz.so.1", "sbin/old", true)]
    public void PartialUpgradeChecksExactBusyboxTrigger(string origin, string payload, string? removed, bool trigger)
    {
        const string patterns = "/bin /usr/bin /sbin /usr/sbin /lib/modules/* /usr/lib/modules/*";
        var prior = RuntimeUpdatePolicy.Names.Append("apk-tools").Select(name => BasePackage(name, "aarch64")).ToDictionary(p => p.Name);
        var installed = prior.Values.ToDictionary(p => p.Name, p => p with
        {
            Version = p.Origin switch { "busybox" => "1.37.0-r35", "openssl" => "3.5.10-r0", "zlib" => "1.4-r0", _ => p.Version }
        });
        foreach (var p in installed.Values.Where(p => p.Origin != origin))
            prior[p.Name] = p;
        var controls = RuntimeUpdatePolicy.Names.ToDictionary(name => name, _ =>
            new AlpineRepository.VerifiedPackage("aarch64", [], "", new Dictionary<string, AlpineRepository.Script>(), null, ""));
        controls["busybox"] = controls["busybox"] with
        {
            Scripts = new Dictionary<string, AlpineRepository.Script> { [".trigger"] = new([1], (UnixFileMode)493, 0, 0) },
            Triggers = patterns,
            Files = [new("bin/busybox", "", null, 493, 0, 0, "")]
        };
        string[] upgrades = origin == "openssl" ? ["libcrypto3", "libssl3"] : ["zlib"];
        var log = InstallHeader("aarch64");
        for (int i = 0; i < upgrades.Length; i++)
        {
            var name = upgrades[i];
            var path = name == "libssl3" ? "usr/lib/libssl.so.3" : payload;
            controls[name] = controls[name] with { Files = [new(path, "", null, 420, 0, 0, "")] };
            log.Append($"({i + 1}/{upgrades.Length}) Upgrading {name} ({prior[name].Version} -> {installed[name].Version})\n");
        }

        Assert.Equal("20808", Check(trigger));
        Assert.Throws<InvalidDataException>(() => Check(!trigger));
        controls["busybox"] = controls["busybox"] with { Triggers = "/bin /usr/*" };
        Assert.Equal("Unsupported BusyBox trigger patterns.", Assert.Throws<InvalidDataException>(() => Check(trigger)).Message);

        string Check(bool include) => AlpineInstallMetadata.VerifyLog([], Encoding.UTF8.GetBytes(log
            + (include ? "Executing busybox-1.37.0-r35.trigger\n" : "") + "OK: 1.0 MiB in 7 packages\n"),
            prior, installed, controls, removed is null ? [] : [removed], 1 << 20);
    }

    /// <summary>Even a pinned base cannot authorize a conflicting account, invalid ownership or unsupported runtime facts.</summary>
    [Theory]
    [InlineData("root-group", "Unsupported base account layout.")]
    [InlineData("reserved-name", "Unsupported base account layout.")]
    [InlineData("reserved-uid", "Unsupported base account layout.")]
    [InlineData("unowned", "Alpine package would replace a path it did not own.")]
    [InlineData("no-directory", "Invalid Alpine package path record.")]
    [InlineData("nested-file", "Invalid Alpine package path record.")]
    [InlineData("duplicate-owner", "Invalid Alpine package path record.")]
    [InlineData("installed-bytes", "Invalid installed Alpine size.")]
    [InlineData("empty-ca", "Alpine runtime facts differ.")]
    [InlineData("empty-cacerts", "Alpine runtime facts differ.")]
    [InlineData("curl", "Alpine runtime facts differ.")]
    [InlineData("pebble", "Alpine runtime facts differ.")]
    public async Task InspectionRejectsUnsupportedBase(string mutation, string expected)
    {
        const string database = RuntimeUpdatePolicy.Installed;
        using var fixture = new Candidate(repository, configureBase: files =>
        {
            switch (mutation)
            {
                case "root-group": files["etc/group"] = "root:x:0:\n"u8.ToArray(); break;
                case "reserved-name": files["etc/passwd"] = Encoding.UTF8.GetBytes(RootPassword + "keycloak:x:1001:0::/:/bin/sh\n"); break;
                case "reserved-uid": files["etc/passwd"] = Encoding.UTF8.GetBytes(RootPassword + "other:x:1000:0::/:/bin/sh\n"); break;
                case "unowned": ReplaceText(files, database, "R:busybox\n", "R:unrelated\n"); break;
                case "no-directory": ReplaceText(files, database, "F:usr/share/fixture\nR:busybox\n", "R:busybox\n"); break;
                case "nested-file": ReplaceText(files, database, "R:busybox\n", "R:bin/busybox\n"); break;
                case "duplicate-owner": ReplaceText(files, database, "R:busybox\n", "R:busybox\nR:busybox\n"); break;
                case "installed-bytes": ReplaceText(files, database, "I:1048576\n", "I:-1\n"); break;
                case "empty-ca": files["etc/ssl/certs/ca-certificates.crt"] = []; break;
                case "empty-cacerts": files["usr/lib/jvm/java-21-amazon-corretto/lib/security/cacerts"] = []; break;
                case "curl" or "pebble": files["usr/bin/" + mutation] = [1]; break;
                default: throw new ArgumentOutOfRangeException(nameof(mutation));
            }
        });
        var candidate = await fixture.Resolve();
        using var plan = await KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, fixture.Path("snapshot"));
        using var final = FinalImage(candidate, "amd64", "", fixture.RuntimeLayers, files =>
        {
            // Preserve the malformed unchanged record exactly, so only the installed byte count is invalid.
            if (mutation == "installed-bytes")
                ReplaceText(files, database, "I:1048576\n", "I:-1\n");
        });
        var (baseline, observed) = ReadInspectionPair(fixture, final);
        var failure = Assert.Throws<InvalidDataException>(() =>
            KeycloakSecurity.InspectAlpine(candidate, baseline, observed, fixture.Image.Root, [], default));
        Assert.Equal(expected, failure.Message);
        await AssertRejectedBeforeProbe(plan, final);
    }

    /// <summary>Keep the exact platform and installed database even when a new signed payload has no predecessor.</summary>
    [Fact]
    public async Task InspectionBindsPlatformAndRequiresRetainedDatabase()
    {
        using var fixture = new Candidate(repository, configureBase: files =>
        {
            var checksum = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(files["usr/share/fixture/busybox"]));
            Assert.True(files.Remove("usr/share/fixture/busybox"));
            ReplaceText(files, RuntimeUpdatePolicy.Installed, $"R:busybox\nZ:Q1{checksum}\n", "");
        });
        var candidate = await fixture.Resolve();
        using var final = FinalImage(candidate, "amd64", "", fixture.RuntimeLayers);
        var (baseline, observed) = ReadInspectionPair(fixture, final);
        var checks = new List<KeycloakObservedCheck>();
        KeycloakSecurity.InspectAlpine(candidate, baseline, observed, fixture.Image.Root, checks, default);
        Assert.Contains(checks, x => x.Id == "payload:usr/share/fixture/busybox");
        Reject(observed with { Platform = "linux/arm64" }, "Alpine image does not retain the verified base.");
        Reject(observed with { Entries = observed.Entries.RemoveAll(x => x.Path == RuntimeUpdatePolicy.Installed) },
            "Missing runtime database or pinned key.");

        void Reject(ObservedOciImage image, string expected) => Assert.Equal(expected, Assert.Throws<InvalidDataException>(() =>
            KeycloakSecurity.InspectAlpine(candidate, baseline, image, fixture.Image.Root, [], default)).Message);
    }

    private static (ObservedOciImage Baseline, ObservedOciImage Final) ReadInspectionPair(Candidate fixture, TinyImageFixture final)
    {
        HashSet<string> paths = [.. AlpineInstallMetadata.Paths, "etc/apk/keys/" + AlpineFixture.KeyName];
        var baseline = OciReader.ReadRuntime(fixture.Image.Root, fixture.Seed, fixture.Update, paths, default);
        var image = final.Image;
        return (baseline, new OciReader().Read(final.ArchivePath,
            new(null, image.PlatformManifest, image.Platform, image.ConfigDigest!, image.DiffIds, PayloadPaths: paths)));
    }

    private static void AddBusyboxUpgrade(Dictionary<string, byte[]> files, AlpinePackage busybox)
    {
        var hex = Convert.ToHexStringLower(Convert.FromBase64String(busybox.Checksum[2..]));
        var prefix = $"busybox-{busybox.Version}.X1{hex}";
        files["lib/apk/db/scripts.tar.gz"] = AlpineFixture.Archive(writer =>
        {
            AlpineFixture.WriteFile(writer, prefix + ".post-upgrade", Encoding.UTF8.GetBytes(AlpineFixture.UpgradeMarker), mode: 493);
            AlpineFixture.WriteFile(writer, prefix + ".trigger", Encoding.UTF8.GetBytes(AlpineFixture.TriggerMarker), mode: 493);
        });
        files["lib/apk/db/triggers"] = Encoding.UTF8.GetBytes($"{busybox.Checksum} /bin /sbin\n");
        var upgrade = $"Upgrading busybox (1.37.0-r31 -> {busybox.Version})\n";
        ReplaceText(files, "var/log/apk.log", upgrade, upgrade + $"  Executing busybox-{busybox.Version}.post-upgrade\n");
        ReplaceText(files, "var/log/apk.log", "OK:", $"Executing busybox-{busybox.Version}.trigger\nOK:");
        foreach (var suffix in new[] { "", "-" })
        {
            ReplaceText(files, "etc/passwd" + suffix, RootPassword, RootPassword + "klogd:x:100:101:klogd:/dev/null:/sbin/nologin\n");
            ReplaceText(files, "etc/shadow" + suffix, RootShadow, RootShadow + "klogd:!:20808:0:99999:7:::\n");
            var group = "etc/group" + suffix;
            files[group] = [.. files[group], .. "klogd:x:101:klogd\n"u8];
        }
    }

    private static void ReplaceText(Dictionary<string, byte[]> files, string path, string from, string to)
    {
        var text = Encoding.UTF8.GetString(files[path]);
        Assert.Contains(from, text);
        files[path] = Encoding.UTF8.GetBytes(text.Replace(from, to, StringComparison.Ordinal));
    }

    private static Dictionary<string, byte[]> RuntimeFiles(string arch, byte[] key, byte[]? retainedIndex = null)
    {
        var files = new Dictionary<string, byte[]>
        {
            ["etc/apk/keys/" + AlpineFixture.KeyName] = key,
            ["etc/apk/world"] = "apk-tools\nbusybox\n"u8.ToArray(),
            ["lib/apk/db/scripts.tar.gz"] = AlpineFixture.EmptyScripts(),
            ["lib/apk/db/triggers"] = [],
            ["var/log/apk.log"] = "initial\n"u8.ToArray(),
            ["etc/passwd"] = Encoding.UTF8.GetBytes(RootPassword),
            ["etc/group"] = Encoding.UTF8.GetBytes(RootGroup),
            ["etc/shadow"] = Encoding.UTF8.GetBytes(RootShadow),
            ["etc/ssl/certs/ca-certificates.crt"] = [1],
            ["usr/lib/jvm/java-21-amazon-corretto/lib/security/cacerts"] = [2],
            ["usr/bin/java"] = [3],
            ["usr/share/fixture/zlib-old"] = [4]
        };
        // For a zlib-only upgrade, retain every other signed identity. The installed binsh
        // record always claims portability, even in the negative fixture with a native control.
        var retained = retainedIndex is null ? null : AlpineRepository.Inventory(retainedIndex, false, default)
            .Where(p => p.Name != "zlib").ToDictionary(p => p.Name);
        var db = new StringBuilder();
        foreach (var name in RuntimeUpdatePolicy.Names.Append("apk-tools").Order(StringComparer.Ordinal))
        {
            var package = retained?.GetValueOrDefault(name) ?? BasePackage(name, arch);
            if (retained is not null && name == "busybox-binsh")
                package = package with { Architecture = "noarch" };
            db.Append(InstalledRecord(package));
            files["usr/share/fixture/" + name] = Encoding.UTF8.GetBytes(package.Version);
        }
        files[RuntimeUpdatePolicy.Installed] = Encoding.UTF8.GetBytes(db.ToString());
        return files;
    }

    private static AlpinePackage BasePackage(string name, string arch)
    {
        var (origin, version) = name switch
        {
            "apk-tools" => ("apk-tools", "3.0.9-r0"),
            "libcrypto3" or "libssl3" => ("openssl", "3.5.9-r0"),
            "zlib" => ("zlib", "1.3.2-r1"),
            _ => ("busybox", "1.37.0-r31")
        };
        var identity = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name))[..20];
        return new(name, version, origin, arch, "Q1" + Convert.ToBase64String(identity), 123, [], []);
    }

    private static string InstalledRecord(AlpinePackage p)
    {
        var retired = p is { Name: "zlib", Version: "1.3.2-r1" } ? "R:zlib-old\n" : "";
        var bytes = Encoding.UTF8.GetBytes(p.Version);
        var installedBytes = p.Name == "apk-tools" ? 1 << 20 : bytes.Length;
        var checksum = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(bytes));
        var depends = p.Dependencies.Length == 0 ? "" : $"D:{string.Join(' ', p.Dependencies)}\n";
        var provides = p.Provides.Length == 0 ? "" : $"p:{string.Join(' ', p.Provides)}\n";
        return $"C:{p.Checksum}\nP:{p.Name}\nV:{p.Version}\nA:{p.Architecture}\nS:{p.Size}\nI:{installedBytes}\n"
            + $"T:Synthetic {p.Name}\nL:MIT\no:{p.Origin}\nt:0\n{depends}{provides}"
            + $"F:usr/share/fixture\nR:{p.Name}\nZ:Q1{checksum}\n{retired}\n";
    }

    private static TinyImageFixture FinalImage(RuntimePackageResolution candidate, string architecture, string mutation,
        IReadOnlyList<Layer> prefix, Action<Dictionary<string, byte[]>>? configure = null)
    {
        var files = new Dictionary<string, byte[]>
        {
            ["etc/passwd-"] = Encoding.UTF8.GetBytes(RootPassword),
            ["etc/group-"] = Encoding.UTF8.GetBytes(RootGroup),
            ["etc/shadow-"] = Encoding.UTF8.GetBytes(RootShadow),
            ["etc/passwd"] = Encoding.UTF8.GetBytes(RootPassword + $"keycloak:x:{(mutation == "account" ? 0 : 1000)}:0::/opt/keycloak:/sbin/nologin\n"),
            ["etc/group"] = "root:x:0:root,keycloak\n"u8.ToArray(),
            ["etc/shadow"] = Encoding.UTF8.GetBytes(RootShadow + "keycloak:!:20808:0:99999:7:::\n")
        };
        var db = new StringBuilder();
        var world = new StringBuilder("apk-tools\n");
        var inventory = mutation == "inventory"
            ? candidate.Inventory.Where(p => p.Name != "busybox")
            : candidate.Inventory;
        foreach (var p in inventory)
        {
            if (p.Name == "apk-tools")
            {
                db.Append(InstalledRecord(mutation == "unchanged-size" ? p with { Size = p.Size + 1 } : p));
                continue;
            }
            db.Append(InstalledRecord(mutation == "managed-size" && p.Name == "busybox" ? p with { Size = p.Size + 1 } : p));
            world.Append($"{p.Name}><{p.Checksum}\n");
            files["usr/share/fixture/" + p.Name] = Encoding.UTF8.GetBytes(mutation == "payload" && p.Name == "busybox" ? "wrong" : p.Version);
        }
        if (mutation == "duplicate-package")
            db.Append(db);
        if (mutation == "checksum")
            db.Replace("C:Q1", "C:invalid");
        if (mutation == "unchanged-field")
            db.Replace("R:apk-tools", "R:unexpected");
        if (mutation == "duplicate-file")
            db.Replace("R:busybox\n", "R:busybox\nR:busybox\n");
        if (mutation == "managed-mode")
            db.Replace("R:busybox\n", "R:busybox\na:0:0:4755\n");
        if (mutation == "managed-checksum")
            db.Replace("R:busybox\nZ:Q1", "R:busybox\nZ:Q1invalid");
        if (mutation == "managed-extra")
            db.Replace("P:busybox\n", "P:busybox\nr:other-package\n");
        if (mutation == "managed-path")
            db.Replace("R:busybox\n", "R:unexpected\n");
        files[RuntimeUpdatePolicy.Installed] = Encoding.UTF8.GetBytes(db.ToString());
        files["etc/apk/world"] = Encoding.UTF8.GetBytes(world.ToString());
        var log = InstallLog(candidate, architecture);
        files["var/log/apk.log"] = Encoding.UTF8.GetBytes(mutation switch
        {
            "log-time" => log.Replace("03:42:20", "99:00:00", StringComparison.Ordinal),
            "log-size" => log.Replace("1.0 MiB", "900.0 MiB", StringComparison.Ordinal),
            "log-command" => log.Replace("--no-network", "--allow-untrusted", StringComparison.Ordinal),
            "log-upgrade" => log.Replace("Upgrading zlib", "Upgrading other", StringComparison.Ordinal),
            "log-prefix" => log.Replace("initial", "altered", StringComparison.Ordinal),
            _ => log
        });

        switch (mutation)
        {
            case "missing-account": files["etc/passwd"] = files["etc/passwd-"]; break;
            case "group": files["etc/group"] = files["etc/group-"]; break;
            case "backup": files["etc/passwd-"] = files["etc/passwd"]; break;
            case "shadow": files["etc/shadow"] = files["etc/shadow-"]; break;
            case "world": files["etc/apk/world"] = "apk-tools\n"u8.ToArray(); break;
            case "triggers": files["lib/apk/db/triggers"] = "unexpected\n"u8.ToArray(); break;
            case "log": files["var/log/apk.log"] = [.. files["var/log/apk.log"], 10]; break;
            case "extra": files["usr/bin/unexpected"] = [1]; break;
            case "launcher": files["usr/bin/java"] = [4]; break;
            case "prefix": prefix = []; break;
        }
        configure?.Invoke(files);
        if (mutation == "stale-zlib")
            return TinyImageFixture.Create(runtimeFiles: files, architecture: architecture, prefix: prefix);
        var changes = Layer.Create(writer =>
        {
            FileMember(writer, "usr/share/fixture/.wh.zlib-old");
            switch (mutation)
            {
                case "metadata-link":
                    files.Remove("etc/group-");
                    Link(writer, TarEntryType.SymbolicLink, "etc/group-", "group");
                    break;
                case "alias": Link(writer, TarEntryType.SymbolicLink, "usr/bin/other", "java"); break;
                case "hardlink": Link(writer, TarEntryType.HardLink, "usr/bin/java", "usr/share/fixture/busybox"); break;
                case "linked-parent": Link(writer, TarEntryType.SymbolicLink, "usr/share/fixture", "/usr/bin"); break;
                case "deleted": FileMember(writer, "usr/bin/.wh.java"); break;
                case "type": writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "usr/bin/java")); break;
                case "mode" or "uid" or "gid" or "metadata-mode":
                    var path = mutation == "metadata-mode" ? "etc/passwd" : "usr/bin/java";
                    writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, path)
                    {
                        Mode = (UnixFileMode)(mutation is "mode" or "metadata-mode" ? 493 : 420),
                        Uid = mutation == "uid" ? 1 : 0,
                        Gid = mutation == "gid" ? 1 : 0,
                        DataStream = new MemoryStream(files.Remove(path, out var data) ? data : [3])
                    });
                    break;
            }
        });
        return TinyImageFixture.Create(runtimeFiles: files, architecture: architecture, prefix: [.. prefix, changes]);
    }

    private static StringBuilder InstallHeader(string arch)
    {
        var log = new StringBuilder("\nRunning `apk --no-network --no-cache --repositories-file /dev/null add");
        foreach (var file in RuntimeUpdatePolicy.Names.Select(x => x + ".apk").Order(StringComparer.Ordinal))
            log.Append(" /tmp/appsurface-apks/").Append(file);
        log.Append("` at 2026-12-21 03:42:20\n");
        return log.Append($"apk-tools 3.0.9-r0, compiled for {arch}.\n");
    }

    private static string InstallLog(RuntimePackageResolution candidate, string architecture)
    {
        var arch = RuntimeUpdatePolicy.Architecture("linux/" + architecture);
        var log = InstallHeader(arch).Insert(0, "initial\n");
        var number = 0;
        foreach (var name in new[] { "busybox", "busybox-binsh", "zlib", "libcrypto3", "libssl3", "ssl_client" })
        {
            var old = BasePackage(name, arch).Version;
            var version = candidate.Inventory.Single(x => x.Name == name).Version;
            log.Append($"({++number}/6) Upgrading {name} ({old} -> {version})\n");
        }
        return log.Append("OK: 1.0 MiB in 7 packages\n").ToString();
    }
}
