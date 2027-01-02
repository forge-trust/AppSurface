using System.Formats.Tar;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlpineRecovery;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

public sealed partial class AlpineResolutionTests
{
    [Theory]
    [InlineData("truncated")]
    [InlineData("substituted")]
    [InlineData("extra")]
    [InlineData("absent")]
    [InlineData("linked-object")]
    [InlineData("linked-parent")]
    [InlineData("other-platform")]
    [InlineData("other-application")]
    [InlineData("other-profile")]
    [InlineData("withdrawn")]
    [InlineData("wrong-manifest-pin")]
    [InlineData("forged-manifest")]
    [InlineData("wrong-image")]
    [InlineData("wrong-order")]
    [InlineData("wrong-receipt")]
    [InlineData("wrong-context")]
    [InlineData("duplicate-property")]
    [InlineData("missing-history")]
    [InlineData("unconfirmed-first-use")]
    public async Task RecoveryRejectsBrokenOrSubstitutedBackup(string mutation)
    {
        using var owner = new RecoveryFixture(repository);
        var source = await owner.CreateAsync();
        var exported = await Recovery.RunAsync(source);
        var job = source with
        {
            Operation = "restore",
            Source = source.Destination,
            Destination = owner.PathOf("download"),
            ManifestSha256 = exported.ManifestSha256
        };
        var pins = RetentionStore.Read<Pins>(job.PinsFile);
        var objects = TestPathUtils.PathUnder(job.Source, "capture", "objects");
        var material = Directory.EnumerateFiles(objects).First(path => Path.GetFileName(path) != "snapshot.json");
        var manifest = TestPathUtils.PathUnder(job.Source, "manifest.json");
        var wrong = new string('0', 64);
        switch (mutation)
        {
            case "truncated": File.WriteAllBytes(material, []); break;
            case "substituted": File.WriteAllText(material, "changed"); break;
            case "extra": File.WriteAllText(TestPathUtils.PathUnder(objects, "surprise"), "extra"); break;
            case "absent": File.Delete(TestPathUtils.PathUnder(job.Source, "scans.json")); break;
            case "linked-object":
                var original = owner.PathOf("outside");
                File.Move(material, original);
                File.CreateSymbolicLink(material, original);
                break;
            case "linked-parent":
                Directory.CreateSymbolicLink(owner.PathOf("alias"), job.Source);
                job = job with { Source = owner.PathOf("alias") };
                break;
            case "other-platform": Write(job.StateFile, owner.State with { Platform = "linux/arm64" }); break;
            case "other-application": Write(job.StateFile, owner.State with { Application = "other" }); break;
            case "other-profile": Write(job.StateFile, owner.State with { Profile = "other" }); break;
            case "withdrawn": owner.WithdrawSigner(); break;
            case "wrong-manifest-pin": job = job with { ManifestSha256 = wrong }; break;
            case "forged-manifest":
                File.WriteAllText(manifest, """{"SchemaVersion":1,"Files":[{"Name":"../../outside"}]}""");
                job = job with { ManifestSha256 = KeycloakSecurity.Hash(File.ReadAllBytes(manifest)) };
                break;
            case "wrong-image": Write(job.PinsFile, pins with { Image = pins.Image with { ConfigDigest = "sha256:" + wrong } }); break;
            case "wrong-order":
                Write(job.PinsFile, pins with { Image = pins.Image with { DiffIds = [.. pins.Image.DiffIds.Reverse()] } });
                break;
            case "wrong-receipt": Write(job.PinsFile, pins with { Resolution = wrong }); break;
            case "wrong-context": Write(job.PinsFile, pins with { Context = wrong }); break;
            case "duplicate-property":
                Assert.Equal(exported.Context, pins.Context);
                var valid = File.ReadAllText(job.PinsFile);
                var duplicate = valid.Insert(valid.LastIndexOf('}'), $",\"Context\":{JsonSerializer.Serialize(pins.Context)}");
                File.WriteAllText(job.PinsFile, duplicate);
                Assert.Throws<JsonException>(() => RetentionStore.Read<Pins>(job.PinsFile));
                break;
            case "missing-history": Directory.Delete(owner.History); break;
            case "unconfirmed-first-use": Write(job.StateFile, owner.State with { Head = "" }); break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }

        await Rejected(job);
        Assert.Empty(Directory.EnumerateDirectories(owner.Root, ".recovery-*"));
    }

    [Theory]
    [InlineData("acquisition")]
    [InlineData("seed")]
    [InlineData("inspection")]
    [InlineData("scans")]
    [InlineData("other-image")]
    [InlineData("duplicate")]
    [InlineData("unsafe")]
    [InlineData("blob")]
    public async Task RecoveryChecksArtifactRelationshipsEvenWhenTransportHashesMatch(string mutation)
    {
        using var owner = new RecoveryFixture(repository);
        var job = await owner.CreateAsync();
        var pins = RetentionStore.Read<Pins>(job.PinsFile);
        var wrong = new string('0', 64);
        string Input(string file) => TestPathUtils.PathUnder(job.Source, file);
        string Change(string file, Action<JsonNode> change)
        {
            var input = Input(file);
            var document = JsonNode.Parse(File.ReadAllBytes(input))!;
            change(document);
            Write(input, document);
            return KeycloakSecurity.Hash(File.ReadAllBytes(input));
        }

        switch (mutation)
        {
            case "acquisition":
                pins = pins with { Acquisition = Change("acquisition.json", node => node["acquiredUtc"] = DateTimeOffset.UnixEpoch) };
                break;
            case "seed": Change("seed.json", node => node["resourceLimits"]!["maxOperationSeconds"] = 1); break;
            case "inspection":
                pins = pins with { Inspection = Change("inspection.json", node => node["planDigest"] = wrong) };
                break;
            case "scans":
                pins = pins with { Scans = Change("scans.json", node => node[0]!["ConfigDigest"] = "sha256:" + wrong) };
                break;
            case "other-image":
                using (var other = Tests.TinyImageFixture.Create())
                    File.Copy(other.ArchivePath, Input("image.tar"), overwrite: true);
                break;
            case "duplicate":
            case "unsafe":
            case "blob":
                RewriteExport(Input("image.tar"), mutation);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        Write(job.PinsFile, pins with { Export = KeycloakSecurity.Hash(File.ReadAllBytes(Input("image.tar"))) });
        await Rejected(job);
        Assert.Empty(Directory.EnumerateFileSystemEntries(owner.History));
    }

    private static void RewriteExport(string archive, string mutation)
    {
        using var input = new MemoryStream(File.ReadAllBytes(archive));
        using var reader = new TarReader(input);
        using var writer = new TarWriter(File.Create(archive));
        while (reader.GetNextEntry() is { } entry)
        {
            if (mutation == "blob" && entry.Name.StartsWith("blobs/", StringComparison.Ordinal))
                entry.DataStream = new MemoryStream([1, 2, 3]);
            writer.WriteEntry(entry);
        }
        if (mutation != "blob")
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, mutation == "unsafe" ? "../other" : "index.json")
            {
                DataStream = new MemoryStream([1])
            });
    }

    [Fact]
    public async Task RecoveryRejectsRollbackAndCrashAtEitherHeadBoundary()
    {
        using var owner = new RecoveryFixture(repository);
        var first = await owner.CreateAsync();
        owner.AddSyntheticSlot(first);
        var old = new RecoveryJob("history", owner.History, owner.PathOf("older-backup"), owner.StateFile);
        await Recovery.RunAsync(old);
        var second = await owner.CreateAsync("next");
        var head = RetentionStore.Read<Pins>(second.PinsFile).Resolution;
        var backup = old with { Destination = owner.PathOf("new-backup") };
        var restoreOld = backup with { Source = old.Destination, Destination = owner.PathOf("restored-old") };
        owner.AddSyntheticSlot(second, saveHead: false);
        await Rejected(backup);
        await Rejected(second);
        Write(owner.StateFile, owner.State with { Status = "Appending" });
        await Rejected(restoreOld);
        Write(owner.StateFile, owner.State with { Head = head });
        await Rejected(restoreOld);
        await Rejected(first);
        var saved = await Recovery.RunAsync(backup);
        Assert.Equal(2, saved.Receipts);
        Assert.Equal(head, saved.Head);
        var before = Inventory(backup.Destination);
        await Assert.ThrowsAsync<InvalidDataException>(() => Recovery.RunAsync(backup));
        Assert.Equal(before, Inventory(backup.Destination));

        var genesis = TestPathUtils.PathUnder(owner.History, owner.State.Scope(), "first.json");
        File.AppendAllText(genesis, " ");
        await Rejected(backup with { Destination = owner.PathOf("tampered") });
        File.Delete(genesis);
        await Rejected(backup with { Destination = owner.PathOf("lost") });
        File.Delete(owner.StateFile);
        await Rejected(restoreOld);
    }

    [Fact]
    public async Task RecoveryInterruptedPublicationNeverReplacesOrExposesPartialOutput()
    {
        using var owner = new RecoveryFixture(repository);
        var job = await owner.CreateAsync();
        var before = Inventory(job.Source);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RetentionStore.PublishAsync(job.Destination, false, async stage =>
            {
                await RetentionStore.CopyAsync(job.Source, stage, "image.tar", RetentionStore.ObjectLimit, stop.Token);
                stop.Cancel();
                return true;
            }, stop.Token));
        Assert.False(Path.Exists(job.Destination));
        Assert.Empty(Directory.EnumerateDirectories(owner.Root, ".recovery-*"));
        Assert.Equal(before, Inventory(job.Source));
        await Rejected(job with { Destination = TestPathUtils.PathUnder(job.Source, "nested") });
        await Rejected(job with { Destination = TestPathUtils.PathUnder(owner.History, "nested") });
        var success = await Recovery.RunAsync(job);
        Assert.Equal("Pending", success.Status);
        Assert.Equal(before, Inventory(job.Source));
    }
}
