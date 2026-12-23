using System.Formats.Tar;
using System.Text;
using static ForgeTrust.AppSurface.Auth.Keycloak.AlpineRepository;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

/// <summary>Verify installed scripts and triggers without running any package code.</summary>
public sealed class AlpineScriptsTests
{
    private static readonly KeycloakResourceLimits Limits = new(1 << 20, 64, 1 << 20, 1 << 20, 10);
    private static readonly AlpinePackage Old = Package("busybox", "1.37.0-r31", 1);
    private static readonly AlpinePackage New = Package("busybox", "1.37.0-r35", 2);
    private static readonly AlpinePackage Fixed = Package("java-common", "1.0-r2", 3);
    private static readonly Script Upgrade = new("upgrade"u8.ToArray(), (UnixFileMode)493, 0, 0);
    private static readonly Script Trigger = new("trigger"u8.ToArray(), (UnixFileMode)493, 0, 0);

    /// <summary>Both upgraded and retained script records must match authenticated input.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AcceptsExactTransition(bool upgrade) => Verify(upgrade ? Old : New, "");

    /// <summary>Only the exact APK v2 lifecycle member names may be carried into the installed script database.</summary>
    [Fact]
    public void ControlScriptNamesAreClosedAndCaseSensitive()
    {
        foreach (var kind in new[] { ".pre-install", ".post-install", ".pre-upgrade", ".post-upgrade", ".pre-deinstall", ".post-deinstall", ".trigger" })
        {
            Assert.True(AlpineScripts.IsControlScript(kind));
            Assert.False(AlpineScripts.IsControlScript(kind.ToUpperInvariant()));
        }
        Assert.False(AlpineScripts.IsControlScript("trigger"));
        Assert.False(AlpineScripts.IsControlScript(".post-install.bak"));
    }

    /// <summary>Only canonical Q1 identifiers can safely identify scripts to retire from the base.</summary>
    [Fact]
    public void PriorScriptRequiresCanonicalTwentyByteIdentity()
    {
        var archive = AlpineFixture.EmptyScripts();
        var installed = new Dictionary<string, AlpinePackage> { [New.Name] = New };
        var controls = new Dictionary<string, VerifiedPackage>
        {
            [New.Name] = new(New.Architecture, [], New.Checksum, new Dictionary<string, Script>(), null, "")
        };
        foreach (var checksum in new[] { "Q2" + Old.Checksum[2..], "Q1!", "Q1AQ==", Old.Checksum + " " })
        {
            var prior = new Dictionary<string, AlpinePackage> { [Old.Name] = Old with { Checksum = checksum } };
            var failure = Assert.Throws<InvalidDataException>(() =>
                AlpineScripts.Verify(archive, archive, [], [], prior, installed, controls, Limits, default));
            Assert.Equal("Invalid Alpine script identity.", failure.Message);
        }
    }

    /// <summary>Script verification cannot add or remove package owners, including a same-count substitution.</summary>
    [Fact]
    public void ScriptsRequireTheSameOwnersBeforeAndAfter()
    {
        var archive = AlpineFixture.EmptyScripts();
        var prior = new Dictionary<string, AlpinePackage> { [Old.Name] = Old };
        var installed = new Dictionary<string, AlpinePackage>();
        var controls = new Dictionary<string, VerifiedPackage>();
        Reject("Alpine package set differs.");
        installed.Add(Fixed.Name, Fixed);
        Reject("Alpine package set differs.");
        installed.Clear();
        installed.Add(New.Name, New);
        controls.Add(Fixed.Name, new(Fixed.Architecture, [], Fixed.Checksum, new Dictionary<string, Script>(), null, ""));
        Reject("Alpine script control identity differs.");

        void Reject(string expected) => Assert.Equal(expected, Assert.Throws<InvalidDataException>(() =>
            AlpineScripts.Verify(archive, archive, [], [], prior, installed, controls, Limits, default)).Message);
    }

    /// <summary>One altered archive, script, control or trigger must invalidate the complete transition.</summary>
    [Theory]
    [InlineData("bytes")]
    [InlineData("mode")]
    [InlineData("uid")]
    [InlineData("gid")]
    [InlineData("name")]
    [InlineData("identity")]
    [InlineData("control")]
    [InlineData("unchanged")]
    [InlineData("link")]
    [InlineData("extra")]
    [InlineData("duplicate")]
    [InlineData("trailing")]
    [InlineData("truncated")]
    [InlineData("expanded")]
    [InlineData("entries")]
    [InlineData("trigger-text")]
    [InlineData("trigger-missing")]
    [InlineData("trigger-unknown")]
    [InlineData("trigger-duplicate")]
    [InlineData("trigger-ending")]
    public void RejectsDrift(string mutation) => Assert.Throws<InvalidDataException>(() => Verify(Old, mutation));

    /// <summary>Matching version and checksum never excuse script drift on a retained package.</summary>
    [Fact]
    public void UnchangedControlMustMatchBase() =>
        Assert.Throws<InvalidDataException>(() => Verify(New, "stale-base"));

    private static void Verify(AlpinePackage before, string mutation)
    {
        var prior = Archive(before, mutation == "stale-base" ? "bytes" : "");
        var current = Archive(New, mutation);
        var triggers = New.Checksum + " /bin /sbin\n";
        var retained = Fixed.Checksum + " /usr/lib/jvm\n";
        var after = mutation switch
        {
            "trigger-missing" => retained,
            "trigger-text" => triggers + Fixed.Checksum + " /other\n",
            "trigger-unknown" => triggers + Old.Checksum + " /other\n",
            "trigger-duplicate" => triggers + triggers + retained,
            "trigger-ending" => triggers + retained.TrimEnd(),
            _ => triggers + retained
        };
        var limits = mutation switch
        {
            "expanded" => Limits with { MaxArchiveExpandedBytes = 1024 },
            "entries" => Limits with { MaxArchiveEntries = 1 },
            _ => Limits
        };
        var control = new VerifiedPackage("aarch64", [], mutation == "identity" ? Old.Checksum : New.Checksum,
            new Dictionary<string, Script> { [mutation == "control" ? ".unknown" : ".post-upgrade"] = Upgrade }, "/bin /sbin", "");
        AlpineScripts.Verify(prior, current, Encoding.UTF8.GetBytes(before.Checksum + " /bin /sbin\n" + retained),
            Encoding.UTF8.GetBytes(after), new[] { before, Fixed }.ToDictionary(x => x.Name),
            new[] { New, Fixed }.ToDictionary(x => x.Name), new Dictionary<string, VerifiedPackage> { ["busybox"] = control },
            limits, default);
    }

    private static byte[] Archive(AlpinePackage package, string mutation)
    {
        var bytes = AlpineFixture.Archive(writer =>
        {
            var script = mutation switch
            {
                "bytes" => Upgrade with { Bytes = [1] },
                "mode" => Upgrade with { Mode = (UnixFileMode)420 },
                "uid" => Upgrade with { Uid = 1 },
                "gid" => Upgrade with { Gid = 1 },
                _ => Upgrade
            };
            Write(package, mutation == "name" ? ".post-install" : ".post-upgrade", script);
            Write(Fixed, ".trigger", mutation == "unchanged" ? Trigger with { Bytes = [1] } : Trigger);
            if (mutation is "duplicate" or "extra")
                Write(package, mutation == "duplicate" ? ".post-upgrade" : ".trigger", script);

            void Write(AlpinePackage owner, string kind, Script value)
            {
                var hex = Convert.ToHexStringLower(Convert.FromBase64String(owner.Checksum[2..]));
                var name = $"{owner.Name}-{owner.Version}.X1{hex}{kind}";
                if (mutation == "link" && owner == Fixed)
                    writer.WriteEntry(new UstarTarEntry(TarEntryType.SymbolicLink, name) { LinkName = "other" });
                else
                    AlpineFixture.WriteFile(writer, name, value.Bytes, (int)value.Mode, (int)value.Uid, (int)value.Gid);
            }
        });
        return mutation switch { "trailing" => [.. bytes, 127], "truncated" => bytes[..^1], _ => bytes };
    }

    private static AlpinePackage Package(string name, string version, byte marker) =>
        new(name, version, name, "aarch64", "Q1" + Convert.ToBase64String(Enumerable.Repeat(marker, 20).ToArray()), 1, [], []);
}
