using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Checks that the coverage store drops runs whose output is gone and keeps every run it cannot prove gone.</summary>
[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-state")]
public sealed class CoverageArtifactStoreDeletedRunTests
{
    [Theory]
    [InlineData("output")]
    [InlineData("parent")]
    [InlineData("replaced")]
    public async Task ApplyDropsOnlyTheRunWhoseOutputWasDeletedOrReplaced(string change)
    {
        using var fixture = new Fixture();
        var kept = await fixture.RegisterAsync("kept/output");
        var gone = await fixture.RegisterAsync("gone/output");
        // Moving the directory away keeps its file ID in use, so the replacement always has a different identity.
        if (change == "replaced") Directory.Move(gone.OutputPath, gone.OutputPath + "-moved");
        else Directory.Delete(change == "parent" ? Path.GetDirectoryName(gone.OutputPath)! : gone.OutputPath, recursive: true);
        if (change == "replaced") Directory.CreateDirectory(gone.OutputPath);
        var before = File.ReadAllBytes(fixture.RegistryPath);

        Assert.Equal([gone.ManifestBase.RunId], fixture.Store.ForgetDeletedRuns(apply: false, CancellationToken.None));
        Assert.Equal(before, File.ReadAllBytes(fixture.RegistryPath));
        Assert.Equal([gone.ManifestBase.RunId], fixture.Store.ForgetDeletedRuns(apply: true, CancellationToken.None));

        Assert.Equal([kept.ManifestBase.RunId], fixture.RegisteredRunIds());
        var after = File.ReadAllBytes(fixture.RegistryPath);
        Assert.Empty(fixture.Store.ForgetDeletedRuns(apply: true, CancellationToken.None));
        Assert.Equal(after, File.ReadAllBytes(fixture.RegistryPath));
    }

    [Theory]
    [InlineData("other-volume")]
    [InlineData("malformed-identity")]
    [InlineData("relative-path")]
    [InlineData("superseded")]
    [InlineData("pinned")]
    [InlineData("archived")]
    [InlineData("reserved")]
    public async Task ApplyKeepsRunsThatAreProtectedOrNotProvenDeleted(string reason)
    {
        using var fixture = new Fixture();
        var run = await fixture.RegisterAsync("output");
        Directory.Delete(run.OutputPath, recursive: true);
        fixture.ChangeRegistry(registry =>
        {
            var item = registry["Registrations"]!.AsArray().Single()!.AsObject();
            switch (reason)
            {
                case "other-volume": item["OutputIdentity"] = "FileObjectIdentity { DeviceOrVolume = 1, FileId = 2 }"; break;
                case "malformed-identity": item["OutputIdentity"] = "unknown"; break;
                case "relative-path": item["OutputPath"] = "output"; break;
                case "superseded": item["Current"] = false; break;
                case "pinned": item["Pinned"] = true; break;
                case "archived": item["Archived"] = true; break;
                case "reserved":
                    registry["Reservations"]!.AsArray().Add(new JsonObject
                    {
                        ["Id"] = Guid.NewGuid().ToString("N"),
                        ["RunId"] = run.ManifestBase.RunId,
                        ["Bytes"] = 1,
                        ["StartedAtUtc"] = fixture.Clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)
                    });
                    break;
            }
        });

        Assert.Empty(fixture.Store.ForgetDeletedRuns(apply: false, CancellationToken.None));
        Assert.Empty(fixture.Store.ForgetDeletedRuns(apply: true, CancellationToken.None));
        Assert.Equal([run.ManifestBase.RunId], fixture.RegisteredRunIds());
    }

    [CoverageUnixFact]
    public async Task ApplyKeepsARunWhoseOutputCannotBeInspected()
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("This test requires Unix file modes.");

        using var fixture = new Fixture();
        var run = await fixture.RegisterAsync("blocked/output");
        var parent = Path.GetDirectoryName(run.OutputPath)!;
        var mode = File.GetUnixFileMode(parent);
        File.SetUnixFileMode(parent, UnixFileMode.None);
        try
        {
            Assert.Empty(fixture.Store.ForgetDeletedRuns(apply: true, CancellationToken.None));
        }
        finally
        {
            File.SetUnixFileMode(parent, mode);
        }
        Assert.Equal([run.ManifestBase.RunId], fixture.RegisteredRunIds());
    }

    [Theory]
    [InlineData("registered-again")]
    [InlineData("pinned")]
    [InlineData("removed")]
    public async Task ApplyRechecksEachRunUnderTheLock(string change)
    {
        using var fixture = new Fixture();
        var run = await fixture.RegisterAsync("output");
        Directory.Delete(run.OutputPath, recursive: true);
        byte[]? changed = null;

        var forgotten = fixture.Store.ForgetDeletedRuns(apply: true, CancellationToken.None, beforeRemoval: () =>
        {
            fixture.ChangeRegistry(registry =>
            {
                var registrations = registry["Registrations"]!.AsArray();
                var item = registrations.Single()!.AsObject();
                if (change == "registered-again")
                    item["ObservedAtUtc"] = fixture.Clock.GetUtcNow().AddMinutes(1).ToString("O", CultureInfo.InvariantCulture);
                else if (change == "pinned") item["Pinned"] = true;
                else registrations.Clear();
            });
            changed = File.ReadAllBytes(fixture.RegistryPath);
        });

        Assert.Empty(forgotten);
        Assert.Equal(changed, File.ReadAllBytes(fixture.RegistryPath));
    }

    [Fact]
    public async Task AnExhaustedBudgetStopsBeforeCheckingAnyRun()
    {
        using var fixture = new Fixture();
        var run = await fixture.RegisterAsync("output");
        Directory.Delete(run.OutputPath, recursive: true);

        Assert.Empty(fixture.Store.ForgetDeletedRuns(apply: true, CancellationToken.None,
            new CoverageArtifactWorkBudget(fixture.Clock, TimeSpan.Zero)));

        Assert.Equal([run.ManifestBase.RunId], fixture.RegisteredRunIds());
    }

    [Theory]
    [InlineData(6, false)]
    [InlineData(8, true)]
    public async Task AFullRegistryAcceptsRunsAgainAndRestoresCompleteAccountingAfterSevenDays(int days, bool complete)
    {
        using var fixture = new Fixture();
        var seed = await fixture.RegisterAsync("deleted");
        // Create both outputs while their file IDs must be distinct, or the new run can supersede every copy.
        var refused = fixture.CreateRun("refused");
        Directory.Delete(seed.OutputPath, recursive: true);
        fixture.ChangeRegistry(registry =>
        {
            var registrations = registry["Registrations"]!.AsArray();
            var template = registrations.Single()!;
            while (registrations.Count < CoverageArtifactLimits.MaximumRegistrations)
            {
                var copy = template.DeepClone();
                copy["RunId"] = Guid.NewGuid().ToString("N");
                registrations.Add(copy);
            }
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Store.RegisterAsync(refused, CancellationToken.None));
        Assert.False(fixture.Store.GetStatus().IsComplete);

        Assert.Equal(CoverageArtifactLimits.MaximumRegistrations,
            fixture.Store.ForgetDeletedRuns(apply: true, CancellationToken.None).Count);
        await fixture.Store.RegisterAsync(refused, CancellationToken.None);
        Assert.False(fixture.Store.GetStatus().IsComplete);
        fixture.Clock.Advance(TimeSpan.FromDays(days));
        Assert.Empty(fixture.Store.ForgetDeletedRuns(apply: true, CancellationToken.None));

        var status = fixture.Store.GetStatus();
        Assert.Equal(1, status.RegisteredRuns);
        Assert.Equal(complete, status.IsComplete);
        Assert.Equal(complete, status.IncompleteReason is null);
        Assert.Equal(complete ? 0 : 1, status.OverflowObservations.Count);
    }

    [Fact]
    public async Task ACoverageSessionDropsDeletedRunsBeforeItRegisters()
    {
        using var fixture = new Fixture();
        using var home = new EnvironmentVariableScope(CoverageArtifactTestHome.VariableName, fixture.StoreRoot);
        var gone = await fixture.RegisterAsync("gone");
        Directory.Delete(gone.OutputPath, recursive: true);
        using var error = new StringWriter();

        using var session = await CoverageArtifactSession.BeginAsync(TestPathUtils.PathUnder(fixture.RepositoryPath, "next"),
            fixture.RepositoryPath, clean: true, CoverageTextWriters.Create(TextWriter.Null, error), fixture.Clock, CancellationToken.None);

        Assert.Empty(fixture.RegisteredRunIds());
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData(false, "none", 1)]
    [InlineData(true, "complete", 0)]
    public async Task MaintainReportsDeletedRunsAndDropsThemOnlyWithApply(bool apply, string effects, int remaining)
    {
        using var fixture = new Fixture();
        using var home = new EnvironmentVariableScope(CoverageArtifactTestHome.VariableName, fixture.StoreRoot);
        var gone = await fixture.RegisterAsync("gone");
        Directory.Delete(gone.OutputPath, recursive: true);
        using var text = new FakeInMemoryConsole();
        using var json = new FakeInMemoryConsole();

        await new CoverageStorageMaintainCommand().ExecuteAsync(text, CancellationToken.None);
        await new CoverageStorageMaintainCommand { Json = true, Apply = apply }.ExecuteAsync(json, CancellationToken.None);

        Assert.Contains("registrations of deleted runs: 1", text.ReadOutputString(), StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json.ReadOutputString());
        var data = document.RootElement.GetProperty("data");
        Assert.Equal(effects, document.RootElement.GetProperty("sideEffects").GetString());
        Assert.Equal(gone.ManifestBase.RunId, Assert.Single(data.GetProperty("forgottenRunIds").EnumerateArray()).GetString());
        Assert.Equal(0, data.GetProperty("candidateCount").GetInt32());
        Assert.Empty(data.GetProperty("deletedRunIds").EnumerateArray());
        Assert.Equal(remaining, fixture.RegisteredRunIds().Length);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TestDirectory _temp = TestDirectory.Create();

        internal Fixture()
        {
            StoreRoot = TestPathUtils.PathUnder(_temp.Path, "store");
            RepositoryPath = _temp.CreateDirectory("repository");
            Store = CoverageArtifactStore.Open(StoreRoot, Clock);
        }

        internal ManualClock Clock { get; } = new();
        internal CoverageArtifactStore Store { get; }
        internal string StoreRoot { get; }
        internal string RepositoryPath { get; }
        internal string RegistryPath => TestPathUtils.PathUnder(StoreRoot, "registry.json");

        internal CoverageArtifactCurrentRun CreateRun(string name)
        {
            var output = TestPathUtils.PathUnder(RepositoryPath, name);
            Directory.CreateDirectory(output);
            var contents = "coverage"u8.ToArray();
            File.WriteAllBytes(TestPathUtils.PathUnder(output, "coverage.xml"), contents);
            return new CoverageArtifactCurrentRun(
                new CoverageArtifactRunManifest
                {
                    RunId = Guid.NewGuid().ToString("N"),
                    Outcome = "success",
                    CreatedAtUtc = Clock.GetUtcNow(),
                    Version = "deleted-run-tests"
                },
                [new CoverageArtifactInventoryEntry("coverage.xml", contents.Length, Convert.ToHexString(SHA256.HashData(contents)).ToLowerInvariant())],
                output,
                RepositoryPath);
        }

        internal async Task<CoverageArtifactCurrentRun> RegisterAsync(string name)
        {
            var run = CreateRun(name);
            await Store.RegisterAsync(run, CancellationToken.None);
            return run;
        }

        internal string[] RegisteredRunIds() => ReadRegistry()["Registrations"]!.AsArray().Select(item => item!["RunId"]!.GetValue<string>()).ToArray();

        internal void ChangeRegistry(Action<JsonObject> change)
        {
            var registry = ReadRegistry();
            change(registry);
            // Rewriting in place keeps the private permissions the store requires.
            File.WriteAllBytes(RegistryPath, JsonSerializer.SerializeToUtf8Bytes(registry));
        }

        public void Dispose()
        {
            Store.Dispose();
            _temp.Dispose();
        }

        private JsonObject ReadRegistry() => JsonNode.Parse(File.ReadAllBytes(RegistryPath))!.AsObject();
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.Parse("2026-10-22T12:00:00Z", CultureInfo.InvariantCulture);

        public override DateTimeOffset GetUtcNow() => _now;

        internal void Advance(TimeSpan elapsed) => _now += elapsed;
    }
}
