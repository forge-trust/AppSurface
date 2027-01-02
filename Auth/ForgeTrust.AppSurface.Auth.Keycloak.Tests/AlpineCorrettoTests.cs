using System.Formats.Tar;
using System.Text;
using ForgeTrust.AppSurface.Auth.Keycloak.Tests.Tests;
using ForgeTrust.AppSurface.Testing;
using Layer = ForgeTrust.AppSurface.Auth.Keycloak.Tests.Tests.TinyImageFixture.Layer;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

public sealed partial class AlpineResolutionTests
{
    private const string Modules = "usr/lib/jvm/java-21-amazon-corretto/lib/modules";
    private const long Arm64ModuleBytes = 142_831_282;
    private const long Amd64ModuleBytes = 142_691_002;
    private const long Ceiling = 167_772_160;

    /// <summary>Only an independently bound new synthetic seed permits a five-byte increase.</summary>
    [Theory]
    [InlineData("arm64", Arm64ModuleBytes)]
    [InlineData("amd64", Amd64ModuleBytes)]
    public async Task CorrettoGrowthRequiresNewBaseAndPlanBoundResolution(string architecture, long currentSize)
    {
        using var fixture = new Candidate(repository, architecture, ModuleLayer(currentSize));
        var current = await fixture.Resolve();
        using var plan = await KeycloakSecurity.CaptureAsync(current, fixture.Trust, fixture.Path("base"));
        var original = Assert.IsType<CorrettoBase>(plan.Corretto);
        Assert.Equal(currentSize, original.Modules.Length);

        var larger = ModuleLayer(currentSize + 5);
        using var next = new Candidate(repository, architecture, larger);
        var stale = next.Trust with
        {
            MaterialSha256ByIdentity = next.Trust.MaterialSha256ByIdentity.SetItem("runtime-oci",
                fixture.Trust.MaterialSha256ByIdentity["runtime-oci"])
        };
        var denial = await Assert.ThrowsAsync<KeycloakSecurityException>(() => next.Resolve(trust: stale));
        Assert.Equal(KeycloakFailureCode.ProvenanceRejected, denial.Code);
        var candidate = await next.Resolve();
        using var accepted = await KeycloakSecurity.CaptureAsync(candidate, next.Trust, next.Path("updated"));
        var proof = Assert.IsType<CorrettoBase>(accepted.Corretto);
        Assert.Equal(currentSize + 5, proof.Modules.Length);
        Assert.NotEqual(original.Modules.Sha256, proof.Modules.Sha256);
        Assert.NotEqual(plan.Digest, accepted.Digest);
        using var final = FinalImage(candidate, architecture, "", next.RuntimeLayers);
        var command = Command(final);
        await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
            KeycloakSecurity.ResolveLocalImageCoreAsync("local:unbound", default, command));
        await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
            KeycloakSecurity.ResolveLocalImageCoreAsync("local:other-base", default, command, plan));
        var identity = await KeycloakSecurity.ResolveLocalImageCoreAsync("local:updated", default, command, accepted);
        var observed = await KeycloakSecurity.InspectCoreAsync(accepted, identity, default, command);
        var check = Assert.Single(observed.Checks, x => x.Id == "runtime:corretto-modules");
        Assert.Equal(proof.Modules.Sha256, check.Expected);
        Assert.Equal(check.Expected, check.Observed);
        var upper = Layer.Create(w => ModuleFile(w, Modules, currentSize + 5, 0));
        using var overlay = FinalImage(current, architecture, "", [.. fixture.RuntimeLayers, upper]);
        await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
            KeycloakSecurity.InspectCoreAsync(plan, overlay.InspectionImage, default, Command(overlay)));
        accepted.Dispose();
        await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
            KeycloakSecurity.ResolveLocalImageAsync(accepted, "local:disposed"));
    }

    /// <summary>Stream the complete 160 MiB file and check that other limits cannot be inherited or overridden.</summary>
    [Theory]
    [InlineData("arm64")]
    [InlineData("amd64")]
    public async Task CorrettoCeilingIsInclusiveForTheQualifiedRuntimeOnly(string architecture)
    {
        var layer = ModuleLayer(Ceiling);
        using var fixture = new Candidate(repository, architecture, layer);
        var resolved = await fixture.Resolve();
        using var plan = await KeycloakSecurity.CaptureAsync(resolved, fixture.Trust, fixture.Path("snapshot"));
        Assert.Equal(Ceiling, plan.Corretto!.Modules.Length);
        Assert.Equal(128L << 20, OciReader.DefaultLimits.MaxLayerEntryBytes);
        Assert.Equal(256L << 20, OciReader.SourceCaptureLimits.MaxLayerEntryBytes);
        using var over = new Candidate(repository, architecture, ModuleLayer(Ceiling + 1));
        using var wrongReference = new Candidate(repository, architecture, layer, "example.test/amazoncorretto");
        using var wrongPath = new Candidate(repository, architecture, ModuleLayer(Ceiling, Modules + ".other"));
        foreach (var rejected in new[] { over, wrongReference, wrongPath })
            await Assert.ThrowsAsync<KeycloakSecurityException>(() => rejected.Resolve());
        var image = OciReader.ReadRuntime(fixture.Image.Root, fixture.Seed, fixture.Update, new HashSet<string>(), default);
        var expected = new OciExpectedImage(null, image.ManifestDigest, image.Platform, image.ConfigDigest, image.DiffIds);
        var path = fixture.Path("runtime-oci");
        foreach (var limits in new[]
        {
            OciReader.DefaultLimits with { MaxLayerEntryBytes = 32L << 20 },
            OciReader.DefaultLimits with { MaxExpandedLayerBytes = Ceiling },
            OciReader.DefaultLimits with { MaxExpandedTotalBytes = image.ExpandedBytes - 1 }
        })
            Assert.Throws<InvalidDataException>(() => new OciReader(limits).ReadBound(path, expected, plan.Corretto, default));
        Assert.Throws<InvalidDataException>(() => OciReader.ReadRuntime(fixture.Image.Root, fixture.Seed,
            fixture.Update with { SeedRecipeSha256 = new string('a', 64) }, new HashSet<string>(), default));
    }

    /// <summary>Keep the layer prefix identical so only the platform prevents reuse of the module allowance.</summary>
    [Theory]
    [InlineData("arm64", "amd64")]
    [InlineData("amd64", "arm64")]
    public void CorrettoRejectsCrossPlatformReuse(string architecture, string otherArchitecture)
    {
        using var fixture = new Candidate(repository, architecture, ModuleLayer(11));
        var seed = fixture.Seed;
        var update = fixture.Update;
        var proof = Assert.IsType<CorrettoBase>(Measure(seed, update).Corretto);
        Assert.Equal("linux/" + architecture, proof.Platform);

        var otherPlatform = "linux/" + otherArchitecture;
        Assert.Throws<InvalidDataException>(() => Measure(seed, update with { Platform = otherPlatform }));
        var otherSource = seed.SourceImage with { Platform = otherPlatform };
        Assert.Throws<InvalidDataException>(() => Measure(seed with { SourceImage = otherSource }, update));

        using var other = TinyImageFixture.Create(architecture: otherArchitecture, prefix: fixture.RuntimeLayers);
        var image = other.InspectionImage;
        var expected = new OciExpectedImage(null, image.ManifestDigest, image.Platform, image.ConfigDigest, image.DiffIds);
        Assert.Throws<InvalidDataException>(() => new OciReader().ReadBound(other.ArchivePath, expected, proof, default));

        ObservedOciImage Measure(KeycloakSecurityRecipe recipe, RuntimeUpdatePolicy policy) =>
            OciReader.ReadRuntime(fixture.Image.Root, recipe, policy, new HashSet<string>(), default);
    }

    /// <summary>Hidden substitutions must fail even if a later entry could restore the original merged file.</summary>
    [Theory]
    [InlineData("arm64")]
    [InlineData("amd64")]
    public async Task CorrettoRejectsChangedPrefixLinksWhiteoutsAndRestoredOverlays(string architecture)
    {
        var first = ModuleLayer(11);
        using var fixture = new Candidate(repository, architecture, first);
        var candidate = await fixture.Resolve();
        using var plan = await KeycloakSecurity.CaptureAsync(candidate, fixture.Trust, fixture.Path("baseline"));
        var proof = Assert.IsType<CorrettoBase>(plan.Corretto);
        var prefix = fixture.RuntimeLayers;
        var changed = ModuleLayer(11, value: 42);
        Reject([changed, prefix[1]]);
        Reject([first]);
        Reject([prefix[1], first]);
        Reject([first, changed]);
        var compressed = first.Compressed.ToArray();
        compressed[9] ^= 1; // Different gzip OS byte, identical expanded layer.
        Reject([new(compressed, first.DiffId), prefix[1]]);
        var identicalCopy = Layer.Create(w => ModuleFile(w, Modules, 11, 0));
        var sameSizeChange = Layer.Create(w => ModuleFile(w, Modules, 11, 42));
        Reject([.. prefix, sameSizeChange, identicalCopy]);
        Reject([.. prefix, identicalCopy]);
        Reject([.. prefix, sameSizeChange]);
        foreach (var path in new[] { "usr/lib/jvm/java-21-amazon-corretto/lib/.wh.modules", ".wh.usr",
            "usr/lib/.wh..wh..opq", ".wh..wh..opq", Modules + "/child", Modules.ToUpperInvariant(),
            "usr/lib/jvm/default-jvm/lib/modules", "usr/lib/jvm/java-21-amazon-corretto/jre/lib/modules" })
            Reject([.. prefix, Layer.Create(w => FileMember(w, path))]);
        foreach (var kind in new[] { TarEntryType.SymbolicLink, TarEntryType.HardLink })
        {
            Reject([.. prefix, Layer.Create(w => Link(w, kind, Modules, "other"))]);
            Reject([.. prefix, Layer.Create(w => Link(w, kind, "usr/lib", "other"))]);
            Reject([.. prefix, Layer.Create(w => Link(w, kind, "alternate", Modules))]);
        }
        foreach (var alias in new[] { "usr/lib/jvm/default-jvm", "usr/lib/jvm/java-21-amazon-corretto/jre" })
        {
            Reject([.. prefix, Layer.Create(w => Link(w, TarEntryType.SymbolicLink, alias, "alternate"))]);
            Reject([.. prefix, Layer.Create(w => FileMember(w, alias.Insert(alias.LastIndexOf('/') + 1, ".wh.")))]);
        }
        Reject([.. prefix, Layer.Create(w => Link(w, TarEntryType.SymbolicLink, "usr/lib/redirect",
            "jvm/default-jvm/lib/modules"))]);
        Reject([.. prefix, Layer.Create(w => Link(w, TarEntryType.SymbolicLink, "usr/lib/redirect",
            "../../" + Modules))]);
        Reject([.. prefix, Layer.Create(w => Link(w, TarEntryType.SymbolicLink, "usr/lib/redirect",
            "./jvm//other/../default-jvm/jre/./lib/modules"))]);
        Reject([.. prefix, Layer.Create(w => Link(w, TarEntryType.HardLink, "opt/redirect",
            "usr//lib/./jvm/default-jvm/lib/modules"))]);
        foreach (var directory in new[] { "/usr/lib/jvm/java-21-amazon-corretto/lib", "/usr/lib/jvm/default-jvm/lib" })
            Reject([.. prefix, Layer.Create(w =>
            {
                Link(w, TarEntryType.SymbolicLink, "readback", "/via/modules");
                Link(w, TarEntryType.SymbolicLink, "via", directory);
            })]);
        Reject([.. prefix, Layer.Create(w => Link(w, TarEntryType.SymbolicLink, "alias",
            "/usr/lib/jvm/java-21-amazon-corretto/jre/lib/modules"))]);
        var indirect = Layer.Create(w => Link(w, TarEntryType.SymbolicLink, "alias", "via/../lib/modules"));
        var redirect = Layer.Create(w => Link(w, TarEntryType.SymbolicLink, "via", "/usr/lib/jvm/default-jvm/jre/bin"));
        Reject([.. prefix, indirect, redirect]);
        Reject([.. prefix, redirect, indirect]);
        var ambiguous = Layer.Create(w => Link(w, TarEntryType.SymbolicLink, "root-view", "missing/.."));
        Reject([.. prefix, ambiguous]);
        Reject([.. prefix, ambiguous, Layer.Create(w => FileMember(w, "root-view"))]);
        Reject([.. prefix, ambiguous, Layer.Create(w => w.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "missing")))]);
        var alternate = Layer.Create(w =>
        {
            Link(w, TarEntryType.SymbolicLink, CorrettoBase.Home + "/via", "/other/bin");
            Link(w, TarEntryType.SymbolicLink, "alias", "/" + CorrettoBase.Home + "/via/../lib/modules");
        });
        Reject([.. prefix, alternate, Layer.Create(w => FileMember(w, CorrettoBase.Home + "/.wh.via"))]);
        Reject([.. prefix, alternate, Layer.Create(w => FileMember(w, CorrettoBase.Home + "/via"))]);
        Reject([.. prefix, Layer.Create(w =>
        {
            Link(w, TarEntryType.SymbolicLink, "other/source", "modules");
            Link(w, TarEntryType.HardLink, CorrettoBase.Home + "/lib/copy", "other/source");
        })]);
        var unrelated = Layer.Create(w =>
        {
            FileMember(w, "etc/.wh.retired");
            Link(w, TarEntryType.SymbolicLink, "opt/other-link", "/opt/other/modules");
            Link(w, TarEntryType.SymbolicLink, "parent-view", "tool-bin/..");
            Link(w, TarEntryType.SymbolicLink, "tool-bin", "/other/bin");
            Link(w, TarEntryType.SymbolicLink, "other-view", "tool-bin/..");
            Link(w, TarEntryType.SymbolicLink, "opt/forward", "via/../lib/modules");
            Link(w, TarEntryType.SymbolicLink, "opt/via", "/other/bin");
            Link(w, TarEntryType.SymbolicLink, "opt/reverse", "via/../lib/modules");
            FileMember(w, "opt/ordinary");
            Link(w, TarEntryType.HardLink, "opt/copy", "opt/ordinary");
            Link(w, TarEntryType.SymbolicLink, "usr/lib/unrelated", "./jvm//default-jvm/../other/lib/modules");
            Link(w, TarEntryType.SymbolicLink, "opt/tool", "/other/jre/bin/java");
            Link(w, TarEntryType.SymbolicLink, "opt/alt", "/usr/lib/other/default-jvm");
        });
        using var final = FinalImage(candidate, architecture, "", [.. prefix, unrelated]);
        await KeycloakSecurity.ResolveLocalImageCoreAsync("local:unrelated", default, Command(final), plan);
        var image = final.InspectionImage;
        var expected = new OciExpectedImage(null, image.ManifestDigest, image.Platform, image.ConfigDigest, image.DiffIds);
        Assert.Throws<InvalidDataException>(() =>
            new OciReader().ReadBound(final.ArchivePath, expected, proof with { JavaHome = "/other" }, default));
        foreach (var mismatch in new[] { proof.Modules with { Length = 16 }, proof.Modules with { Sha256 = "sha256:" + new string('a', 64) } })
            Assert.Throws<InvalidDataException>(() =>
                new OciReader().ReadBound(final.ArchivePath, expected, proof with { Modules = mismatch }, default));

        void Reject(IReadOnlyList<Layer> layers)
        {
            using var bad = TinyImageFixture.Create(architecture: architecture, prefix: layers);
            var selected = bad.InspectionImage;
            Assert.Throws<InvalidDataException>(() => new OciReader().ReadBound(bad.ArchivePath,
                new(null, selected.ManifestDigest, selected.Platform, selected.ConfigDigest, selected.DiffIds), proof, default));
        }
    }

    /// <summary>Image root, including a relative walk back to root, gives another route to the modules.</summary>
    [Theory]
    [InlineData("root-view", "/")]
    [InlineData("opt/root-view", "///")]
    [InlineData("root-view", ".")]
    [InlineData("opt/root-view", "../..")]
    [InlineData("root-view", "opt/..")]
    public async Task CorrettoRejectsImageRootLinks(string path, string target)
    {
        var layer = Layer.Create(writer =>
        {
            ModuleParents(writer);
            Link(writer, TarEntryType.SymbolicLink, path, target);
            ModuleFile(writer, Modules, 11, 0);
        });
        using var fixture = new Candidate(repository, "arm64", layer);
        var error = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve());
        Assert.Equal(KeycloakFailureCode.DigestMismatch, error.Code);
    }

    /// <summary>Follow a linked directory before "..", including forward references and later hidden links.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CorrettoChecksLinkedComponentsInEitherOrder(bool forward, bool hide)
    {
        var layer = Layer.Create(writer =>
        {
            ModuleParents(writer);
            writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, CorrettoBase.Home + "/bin"));
            if (forward)
                Alias();
            Link(writer, TarEntryType.SymbolicLink, "via", "/" + CorrettoBase.Home + "/bin");
            if (!forward)
                Alias();
            if (hide)
                FileMember(writer, "via");
            ModuleFile(writer, Modules, 11, 0);
            void Alias() => Link(writer, TarEntryType.SymbolicLink, "alias", "via/../lib/modules");
        });
        using var fixture = new Candidate(repository, "arm64", layer);
        var error = await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve());
        Assert.Equal(KeycloakFailureCode.DigestMismatch, error.Code);
    }

    /// <summary>Cap total link expansion even when a cycle would never produce a complete path.</summary>
    [Theory]
    [InlineData(40, false, true)]
    [InlineData(41, false, false)]
    [InlineData(2, true, false)]
    public async Task CorrettoBoundsArchiveLinkTraversal(int length, bool cycle, bool accepted)
    {
        var layer = Layer.Create(writer =>
        {
            ModuleParents(writer);
            ModuleFile(writer, Modules, 11, 0);
            for (int i = length; i > 0; i--)
            {
                var target = i < length ? $"link-{i + 1}" : cycle ? "link-1" : "unrelated";
                Link(writer, TarEntryType.SymbolicLink, $"link-{i}", target);
            }
        });
        using var fixture = new Candidate(repository, "arm64", layer);
        if (accepted)
            await fixture.Resolve();
        else
            Assert.Equal(KeycloakFailureCode.DigestMismatch,
                (await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve())).Code);
    }

    /// <summary>Bound the expanded path as well as the individual link targets.</summary>
    [Fact]
    public void CorrettoBoundsExpandedTarget()
    {
        var check = new CorrettoModuleCheck(null);
        var deadline = new OciReader.Deadline(default, 1024);
        var links = new Dictionary<string, ObservedFile>();
        Add("via", new string('a', 4094));
        Add("at-limit", "via/b");
        Assert.Throws<InvalidDataException>(() => Add("over-limit", "via/bb"));

        void Add(string name, string target)
        {
            var link = new ObservedFile(name, "symlink", "", 0, 511, 0, 0, target, 0);
            links.Add(name, link);
            check.CheckLinks(links, deadline, link);
        }
    }

    /// <summary>Even an owner-pinned graph cannot substitute an alternate representation or omit an ancestor.</summary>
    [Theory]
    [InlineData("arm64")]
    [InlineData("amd64")]
    public async Task CorrettoRequiresCompleteCanonicalBaseMember(string architecture)
    {
        foreach (var layer in new[]
        {
            Layer.Create(w => FileMember(w, "unrelated")),
            Layer.Create(w => FileMember(w, Modules)),
            Layer.Create(w => { ModuleParents(w); FileMember(w, Modules + "/"); }),
            Layer.Create(w => { ModuleParents(w); Link(w, TarEntryType.HardLink, Modules, "other"); }),
            Layer.Create(w => Link(w, TarEntryType.SymbolicLink, "usr/lib", "other")),
            Layer.Create(w => Link(w, TarEntryType.SymbolicLink, "usr/lib/jvm/default-jvm", "unrelated")),
            Layer.Create(w =>
            {
                ModuleParents(w);
                Link(w, TarEntryType.SymbolicLink, "early", "/usr/lib/jvm/default-jvm/lib/modules");
                ModuleFile(w, Modules, 11, 0);
            }),
            Layer.Create(w => Link(w, TarEntryType.SymbolicLink, "alias", "../../../" + Modules)),
            Layer.Create(w => { ModuleParents(w); w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, Modules)); })
        })
        {
            using var fixture = new Candidate(repository, architecture, layer);
            await Assert.ThrowsAsync<KeycloakSecurityException>(() => fixture.Resolve());
        }
    }

    /// <summary>Never grant a large payload to a prefixed, non-regular, metadata-redirected or noncanonical header.</summary>
    [Fact]
    public void CorrettoPreflightRejectsAliasesBeforePayload()
    {
        var header = new byte[512];
        Encoding.ASCII.GetBytes(Modules).CopyTo(header, 0);
        Encoding.ASCII.GetBytes(Convert.ToString(Ceiling, 8).PadLeft(11, '0')).CopyTo(header, 124);
        "ustar"u8.CopyTo(header.AsSpan(257));
        header[156] = (byte)'0';
        foreach (var offset in new[] { 0, Modules.Length, 99, 156, 157, 257, 345, 499 })
        {
            var bad = header.ToArray();
            bad[offset] ^= 1;
            Reject(bad);
        }
        foreach (var type in "xgLK")
        {
            var metadata = new byte[512];
            metadata[156] = (byte)type;
            Reject([.. metadata, .. header]);
        }
        static void Reject(byte[] bytes)
        {
            using var bounded = new TarBudgetReadStream(new MemoryStream(bytes), 1L << 30, 128L << 20, allowCorrettoModules: true);
            Assert.Throws<InvalidDataException>(() => bounded.ReadExactly(new byte[bytes.Length]));
        }
    }

    // A sparse temporary file streams real bytes through TarWriter, gzip and SHA-256 without allocating
    // a 160 MiB managed buffer. DeleteOnClose applies only to this test's unique input.
    private static Layer ModuleLayer(long length, string path = Modules, byte value = 0) => Layer.Create(writer =>
    {
        ModuleParents(writer);
        Link(writer, TarEntryType.SymbolicLink, "usr/lib/jvm/default-jvm", "java-21-amazon-corretto");
        Link(writer, TarEntryType.SymbolicLink, "usr/lib/jvm/java-21-amazon-corretto/jre", ".");
        ModuleFile(writer, path, length, value);
    });

    private static void ModuleParents(TarWriter writer)
    {
        foreach (var directory in new[] { "usr", "usr/lib", "usr/lib/jvm", "usr/lib/jvm/java-21-amazon-corretto", "usr/lib/jvm/java-21-amazon-corretto/lib" })
            writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, directory) { ModificationTime = DateTimeOffset.UnixEpoch });
    }

    private static void ModuleFile(TarWriter writer, string path, long length, byte value)
    {
        var owned = TestPathUtils.PathUnder(KeycloakSecurity.PrivateTemporaryRoot(), "modules-" + Guid.NewGuid().ToString("N"));
        using var stream = new FileStream(owned, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 8192, FileOptions.DeleteOnClose);
        stream.SetLength(length);
        stream.WriteByte(value);
        stream.Position = 0;
        FileMember(writer, path, stream);
    }

    private static void FileMember(TarWriter writer, string path, Stream? data = null) =>
        writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, path) { DataStream = data, ModificationTime = DateTimeOffset.UnixEpoch });

    private static void Link(TarWriter writer, TarEntryType kind, string path, string target) =>
        writer.WriteEntry(new UstarTarEntry(kind, path) { LinkName = target, ModificationTime = DateTimeOffset.UnixEpoch });
}
