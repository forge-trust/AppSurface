using System.Runtime.Versioning;
using ForgeTrust.AppSurface.Evidence.Validation;
using static ForgeTrust.AppSurface.Testing.TestPathUtils;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class SharedValidationCacheTests
{
    [Fact]
    public void CompiledCatalogContainsUniqueThirdPartyVersions()
    {
        var pins = SharedValidationCache.ReadPins();
        Assert.Contains(pins, p => p.Id == "microsoft.playwright");
        Assert.Contains(pins, p => p.Id == "treesitter.dotnet");
        Assert.Equal(pins.Count, pins.Select(p => (p.Id, p.Version)).Distinct().Count());
        Assert.Equal(pins.Count, pins.Select(p => p.Digest).Distinct().Count());
        Assert.All(pins, p =>
        {
            Assert.False(p.Id.StartsWith("forgetrust.", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(32, Convert.FromHexString(p.Digest).Length);
        });
    }

    [Fact]
    public void ExplicitOutputAndCustomCacheNeverUseSharedStore()
    {
        var root = Path.GetTempPath();
        var settings = new RepositoryCheckSettings(root, "dotnet", root);
        Assert.Null(SharedValidationCache.ForManagedRun(settings));
        Assert.Null(SharedValidationCache.ForManagedRun(settings with { PackageRestoreCache = root }));
    }

    [Fact]
    public void OnlyManagedMacCheckoutsWithTheReviewedGateConfigCanShare()
    {
        var directory = Directory.CreateTempSubdirectory("appsurface-source-policy-");
        try
        {
            var root = directory.FullName;
            var config = PathUnder(root, "NuGet.package-gate.config");
            var settings = new RepositoryCheckSettings(root, "dotnet", root)
            {
                PackageRestoreCache = PathUnder(root, "TestResults", "repository-evidence", "local", ".scratch", "package-restore"),
            };
            Assert.Null(SharedValidationCache.ForManagedRun(settings));
            File.Copy(PathUnder(FindRepoRoot(AppContext.BaseDirectory), "NuGet.package-gate.config"), config);
            var cache = SharedValidationCache.ForManagedRun(settings);
            if (OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("CI") is null &&
                Environment.GetEnvironmentVariable("GITHUB_ACTIONS") is null)
                Assert.NotNull(cache);
            else
                Assert.Null(cache);
            File.AppendAllText(config, "<!-- changed -->");
            Assert.Null(SharedValidationCache.ForManagedRun(settings));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void IndependentWorktreesCannotModifyTheSeedOrEachOther()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var fixture = new Fixture();
        Assert.Equal(0, fixture.Reader.Seed(default));
        Assert.Equal(1, fixture.Writer.Publish(default));
        Assert.Equal(0, fixture.Writer.Publish(default));
        Assert.Equal(1, fixture.Reader.Seed(default));
        var local = PathUnder(fixture.Destination, "lib", "example.dll");
        File.WriteAllText(local, "edited");
        Assert.Equal(0, fixture.Reader.Seed(default));
        Assert.Equal("edited", File.ReadAllText(local));
        Assert.Equal("public", File.ReadAllText(fixture.Original));
        File.WriteAllText(fixture.Original, "writer changed");
        Assert.Equal("public", File.ReadAllText(PathUnder(fixture.Snapshot, "lib", "example.dll")));
        Assert.Equal("edited", File.ReadAllText(local));
        Assert.Empty(Directory.GetDirectories(fixture.Store, ".stage-*"));
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("extra")]
    [InlineData("metadata")]
    [InlineData("permissions")]
    [InlineData("link")]
    [InlineData("directory-link")]
    [InlineData("stale-lock")]
    [InlineData("bad-json")]
    [InlineData("missing-lock")]
    [InlineData("preexisting")]
    public void UntrustedOrAlreadyPresentVersionCannotBeInstalled(string condition)
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var fixture = new Fixture();
        Assert.Equal(1, fixture.Writer.Publish(default));
        var file = PathUnder(fixture.Snapshot, "lib", "example.dll");
        switch (condition)
        {
            case "payload": File.WriteAllText(file, "forged"); break;
            case "extra": File.WriteAllText(PathUnder(fixture.Snapshot, "injected.targets"), "extra"); break;
            case "metadata": File.WriteAllText(PathUnder(fixture.Snapshot, ".nupkg.metadata"), "{}"); break;
            case "permissions": File.SetUnixFileMode(file, UnixFileMode.UserRead); break;
            case "link": File.CreateSymbolicLink(PathUnder(fixture.Snapshot, "alias"), fixture.Original); break;
            case "directory-link": Directory.CreateSymbolicLink(PathUnder(fixture.Snapshot, "alias"), fixture.Store); break;
            case "stale-lock": File.WriteAllText(fixture.Lock, Fixture.LockJson.Replace("trusted", "changed")); break;
            case "bad-json": File.WriteAllText(fixture.Lock, "["); break;
            case "missing-lock": File.Delete(fixture.Lock); break;
            case "preexisting": Directory.CreateDirectory(fixture.Destination); break;
        }
        Assert.Equal(0, fixture.Reader.Seed(default));
        if (condition == "preexisting") Assert.Empty(Directory.GetFileSystemEntries(fixture.Destination));
        else Assert.False(Path.Exists(fixture.Destination));
        Assert.Equal("public", File.ReadAllText(fixture.Original));
        Assert.Empty(Directory.GetDirectories(fixture.Store, ".stage-*"));
    }

    [Fact]
    public void PublicationRejectsForeignSourcesAndUnapprovedContents()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var foreign = new Fixture("https://example.invalid/");
        Assert.Equal(0, foreign.Writer.Publish(default));
        Assert.False(Path.Exists(foreign.Snapshot));
        using var modified = new Fixture();
        File.WriteAllText(modified.Original, "modified");
        Assert.Equal(0, modified.Writer.Publish(default));
        Assert.False(Path.Exists(modified.Snapshot));
    }

    [Fact]
    public void CancellationOrConcurrentWinnerCannotReplaceAnyExistingDirectory()
    {
        if (OperatingSystem.IsMacOS()) CheckPublicationRace();
    }

    [SupportedOSPlatform("macos")]
    private static void CheckPublicationRace()
    {
        using var fixture = new Fixture();
        using var source = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => PackageSnapshotClone.TryCreate(
            fixture.Package, fixture.Snapshot, fixture.Store, fixture.Pin.Digest,
            _ => { source.Cancel(); return true; }, source.Token));
        Assert.False(Path.Exists(fixture.Snapshot));
        Assert.False(PackageSnapshotClone.TryCreate(fixture.Package, fixture.Snapshot, fixture.Store, fixture.Pin.Digest,
            _ => { Directory.CreateDirectory(fixture.Snapshot); return true; }, default));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Snapshot));
        Assert.Empty(Directory.GetDirectories(fixture.Store, ".stage-*"));
        Assert.Throws<OperationCanceledException>(() => fixture.Reader.Seed(source.Token));
    }

    [Fact]
    public void LinkedOrPublicStoreIsSkipped()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var fixture = new Fixture();
        var other = PathUnder(fixture.Root, "unrelated");
        Directory.CreateDirectory(other);
        Directory.CreateSymbolicLink(fixture.Store, other);
        Assert.Equal(0, fixture.Writer.Publish(default));
        Assert.Empty(Directory.GetFileSystemEntries(other));
        Directory.Delete(fixture.Store);
        Directory.CreateDirectory(fixture.Store);
        File.SetUnixFileMode(fixture.Store, UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.UserExecute | UnixFileMode.OtherRead);
        Assert.Equal(0, fixture.Writer.Publish(default));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Store));
    }

    [SupportedOSPlatform("macos")]
    private sealed class Fixture : IDisposable
    {
        public const string LockJson = """
            {"dependencies":{"net10.0":{"Example":{"resolved":"1.0.0","contentHash":"trusted"}}}}
            """;

        public Fixture(string origin = "https://api.nuget.org/v3/index.json")
        {
            var path = Directory.CreateTempSubdirectory("appsurface-shared-package-").FullName;
            Root = path.StartsWith("/var/", StringComparison.Ordinal) ? PathUnder("/private", path.TrimStart('/')) : path;
            var writer = PathUnder(Root, "writer");
            var reader = PathUnder(Root, "reader");
            Package = PathUnder(writer, "example", "1.0.0");
            Destination = PathUnder(reader, "example", "1.0.0");
            Directory.CreateDirectory(PathUnder(Package, "lib"));
            Directory.CreateDirectory(reader);
            Original = PathUnder(Package, "lib", "example.dll");
            File.WriteAllText(Original, "public");
            File.WriteAllText(PathUnder(Package, ".nupkg.metadata"),
                $$"""{"source":"{{origin}}","contentHash":"trusted"}""");
            Lock = PathUnder(Root, "packages.lock.json");
            File.WriteAllText(Lock, LockJson);
            Pin = new("example", "1.0.0", PackageSnapshotClone.Digest(Package, default), "packages.lock.json");
            Store = PathUnder(Root, "store");
            Snapshot = PathUnder(Store, Pin.Digest);
            Writer = new(Root, writer, Store, [Pin]);
            Reader = new(Root, reader, Store, [Pin]);
        }

        public string Root { get; }
        public string Lock { get; }
        public string Store { get; }
        public string Package { get; }
        public string Original { get; }
        public string Destination { get; }
        public string Snapshot { get; }
        public SharedValidationCache.Pin Pin { get; }
        public SharedValidationCache Writer { get; }
        public SharedValidationCache Reader { get; }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
