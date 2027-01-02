using System.Text.Json;
using AlpineRecovery;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

public sealed partial class AlpineResolutionTests
{
    /// <summary>Replay without the worker, its original bindings or any live service, on both supported targets.</summary>
    [Theory]
    [InlineData("amd64")]
    [InlineData("arm64")]
    public async Task RecoveryRestoresPendingAndAcceptedOffline(string architecture)
    {
        var configured = Environment.GetEnvironmentVariable("APPSURFACE_RECOVERY_FIXTURES");
        var root = configured is null ? null : TestPathUtils.PathUnder(configured, architecture);
        using var owner = new RecoveryFixture(repository, architecture, root);
        var first = await owner.CreateAsync();
        var pending = await Recovery.RunAsync(first);
        Assert.Equal("Pending", pending.Status);
        Assert.Equal(0, pending.Receipts);
        var firstVerify = first with
        {
            Operation = "verify",
            Source = first.Destination,
            Destination = owner.PathOf("verified"),
            ManifestSha256 = pending.ManifestSha256
        };
        var empty = owner.PathOf("empty");
        Directory.CreateDirectory(empty);
        var firstState = owner.PathOf("first-use.json");
        File.Copy(owner.StateFile, firstState);
        var firstRestore = firstVerify with
        {
            Operation = "restore",
            Destination = owner.PathOf("pending-restore"),
            History = empty,
            StateFile = firstState
        };
        Assert.Equal(JsonSerializer.Serialize(pending with { Operation = "verify" }),
            JsonSerializer.Serialize(await Recovery.RunAsync(firstVerify)));
        Assert.False(Path.Exists(firstVerify.Destination));
        Assert.Empty(Directory.EnumerateFileSystemEntries(owner.History));
        owner.AddSyntheticSlot(first);
        await Rejected(firstVerify);
        var acceptedFirst = await Recovery.RunAsync(firstVerify with { ExpectedStatus = "Accepted" });
        Assert.Equal(pending.ManifestSha256, acceptedFirst.ManifestSha256);

        var next = await owner.CreateAsync("upgrade");
        var candidate = await Recovery.RunAsync(next);
        Assert.Equal(1, candidate.Receipts);
        Assert.Equal("Pending", candidate.Status);
        owner.AddSyntheticSlot(next);
        var backup = new RecoveryJob("history", owner.History, owner.PathOf("protected"), owner.StateFile);
        var recover = backup with { Source = backup.Destination, Destination = owner.PathOf("recovered-history") };
        var saved = await Recovery.RunAsync(backup);
        Assert.Equal(2, saved.Receipts);
        Assert.Equal(candidate.Resolution, saved.Head);
        var restore = next with
        {
            Operation = "restore",
            Source = next.Destination,
            Destination = owner.PathOf("restored"),
            History = recover.Destination,
            ExpectedStatus = "Accepted",
            ManifestSha256 = candidate.ManifestSha256
        };
        var verify = restore with { Operation = "verify", Destination = owner.PathOf("checked") };
        owner.RemoveUpstream();
        Directory.Move(owner.History, owner.PathOf("lost-journal"));
        Directory.Move(first.Source, owner.PathOf("lost-first"));
        Directory.Move(next.Source, owner.PathOf("lost-upgrade"));
        Assert.Equal(saved, await Recovery.RunAsync(recover));
        var before = Inventory(restore.Source, recover.Source, recover.Destination, firstRestore.Source);
        Assert.Equal(pending.Context, (await Recovery.RunAsync(firstRestore)).Context);
        var verified = await Recovery.RunAsync(verify);
        Assert.Equal("Accepted", verified.Status);
        Assert.False(Path.Exists(verify.Destination));
        var result = await Recovery.RunAsync(restore);
        Assert.Equal(candidate.Context, result.Context);
        Assert.Equal(candidate.Resolution, result.Resolution);
        Assert.Equal(candidate.Image!.DiffIds.ToArray(), result.Image!.DiffIds.ToArray());
        Assert.Equal(candidate.ManifestSha256, result.ManifestSha256);
        Assert.Equal(before, Inventory(restore.Source, recover.Source, recover.Destination, firstRestore.Source));
        Assert.Equal(Inventory(restore.Source), Inventory(TestPathUtils.PathUnder(restore.Destination, "bundle")));
        Assert.Equal(Inventory(owner.PathOf("upgrade-original-context")),
            Inventory(TestPathUtils.PathUnder(restore.Destination, "context")));
        Assert.False(Path.Exists(owner.History));
        Assert.DoesNotContain(owner.Root, JsonSerializer.Serialize(result), StringComparison.Ordinal);

        // Independent package exercise gets only job documents, frozen inputs and synthetic receipts.
        if (root is not null)
        {
            Write(owner.PathOf("export.json"), first with
            {
                Source = owner.PathOf("lost-first"),
                Destination = owner.PathOf("external-bundle"),
                History = empty,
                StateFile = firstState
            });
            Write(owner.PathOf("verify.json"), firstVerify with
            {
                Source = owner.PathOf("external-bundle"),
                Destination = owner.PathOf("external-check"),
                History = empty,
                StateFile = firstState
            });
            Write(owner.PathOf("pending.json"), firstRestore with { Destination = owner.PathOf("external-pending") });
            Write(owner.PathOf("history.json"), recover with { Destination = owner.PathOf("external-history") });
            var external = restore with { Destination = owner.PathOf("external-accepted"), History = owner.PathOf("external-history") };
            Write(owner.PathOf("accepted.json"), external);
            Write(owner.PathOf("wrong-pin.json"), external with
            {
                Destination = owner.PathOf("external-rejected"),
                ManifestSha256 = new string('0', 64)
            });
        }

    }

    [Fact]
    public async Task RecoveryPreservesOriginalUtcReceiptBytes()
    {
        using var owner = new RecoveryFixture(repository);
        var job = await owner.CreateAsync();
        var file = TestPathUtils.PathUnder(job.Source, "acquisition.json");
        var original = File.ReadAllText(file);
        Assert.Contains("+00:00", original, StringComparison.Ordinal);
        File.WriteAllText(file, original.Replace("+00:00", "Z", StringComparison.Ordinal));
        var pins = RetentionStore.Read<Pins>(job.PinsFile);
        Write(job.PinsFile, pins with { Acquisition = KeycloakSecurity.Hash(File.ReadAllBytes(file)) });
        await Recovery.RunAsync(job);
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(TestPathUtils.PathUnder(job.Destination, "acquisition.json")));
    }

    private static string[] Inventory(params string[] roots) => roots.SelectMany(root =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(file => Path.GetRelativePath(root, file) + ":" + KeycloakSecurity.Hash(File.ReadAllBytes(file)))).ToArray();

    private static async Task Rejected(RecoveryJob job)
    {
        var error = await Record.ExceptionAsync(() => Recovery.RunAsync(job));
        Assert.True(error is InvalidDataException or KeycloakSecurityException or IOException or JsonException
            or UnauthorizedAccessException or InvalidOperationException, error?.GetType().Name ?? "Expected rejection.");
        Assert.False(Path.Exists(job.Destination));
    }
}
