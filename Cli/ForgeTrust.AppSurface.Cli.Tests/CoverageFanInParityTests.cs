using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-state")]
public sealed class CoverageFanInParityTests(CoverageFanInParityTests.PlatformSource source)
    : IClassFixture<CoverageFanInParityTests.PlatformSource>
{
    [Fact]
    public Task PortableThreePlatformCapturesImportComposeAcceptAndVerifyAgainstExactCurrentPolicy() =>
        source.VerifyOriginalAsync();

    [Fact]
    public async Task RepublishedPlatformInputsAndCompositionPassAcceptanceAndVerificationBeforeMutation()
    {
        using var fixture = await source.CreateComposedAsync();
        var native = fixture.Native;
        Assert.Equal(3, native.Length);
        Assert.True((await CoverageFanIn.AcceptAsync(fixture.Accept(native))).Accepted);
        Assert.True((await CoverageFanIn.VerifyAsync(fixture.Verify(native))).Verified);
    }

    [Fact]
    public async Task CompositionRejectsEachOmittedPlatformAndCapturesFromMixedAttempts()
    {
        using var fixture = await source.CreateCompositionInputsAsync();
        var native = fixture.Native;

        for (var omitted = 0; omitted < native.Length; omitted++)
        {
            var output = Path.Join(fixture.Temp.Path, "omitted-" + omitted);
            var remaining = native.Where((_, index) => index != omitted).ToArray();
            var result = await CoverageFanIn.ComposeAsync(fixture.Compose(remaining, output));
            Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
            Assert.False(Directory.Exists(output));
        }

        var mixedPolicy = fixture.Policy with { Run = fixture.Policy.Run with { Attempt = 2 } };
        var mixedSupplement = fixture.Policy.Supplements[1];
        var mixedWire = fixture.WritePortableCapture(mixedPolicy, mixedSupplement);
        var mixedPath = await fixture.ImportAsync(mixedPolicy, mixedSupplement, mixedWire, "mixed-attempt");
        var mixedSet = native.ToArray();
        mixedSet[1] = mixedPath;
        var mixedOutput = Path.Join(fixture.Temp.Path, "mixed-composition");
        var mixed = await CoverageFanIn.ComposeAsync(fixture.Compose(mixedSet, mixedOutput));
        Assert.Equal(CoverageOperationOutcome.Rejected, mixed.Outcome);
        Assert.False(Directory.Exists(mixedOutput));
    }

    [Fact]
    public async Task ImportRejectsChangedPersistedCoverageAndPreservesReceivingGeneration()
    {
        using var fixture = await source.CreateImportPairAsync();
        var supplement = fixture.Policy.Supplements[0];
        var persisted = fixture.Native[0];
        var receiving = fixture.Receiving;
        var persistedCoverage = TestPathUtils.PathUnder(persisted, "coverage.cobertura.xml");
        File.WriteAllText(persistedCoverage, File.ReadAllText(persistedCoverage)
            .Replace("hits=\"1\"", "hits=\"0\"", StringComparison.Ordinal));
        var before = Snapshot(receiving);

        var result = await CoverageFanIn.CaptureAsync(new(fixture.Policy, fixture.Repository, receiving, supplement.Id,
            ImportDirectory: persisted, OriginalSourceRoot: Path.GetFullPath(fixture.Repository),
            OutputMode: CoverageOutputMode.ReplaceOwned));

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.Equal(before, Snapshot(receiving));
        Assert.Contains("hits=\"0\"", File.ReadAllText(persistedCoverage), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImportAndCompositionRejectTamperedRawCollectorBytes()
    {
        // Keep the failing import separate from the healthy inputs used for the composition fault.
        using var fixture = await source.CreateCompositionInputsAsync();
        var supplement = fixture.Policy.Supplements[0];
        var tamperedWire = fixture.WritePortableCapture(fixture.Policy, supplement);
        File.AppendAllText(TestPathUtils.PathUnder(tamperedWire, "collector.cobertura.xml"), "<!-- tampered -->");
        var importOutput = TestPathUtils.PathUnder(fixture.Temp.Path, "tampered-raw-import");
        var imported = await CoverageFanIn.CaptureAsync(new(fixture.Policy, fixture.Repository, importOutput, supplement.Id,
            ImportDirectory: tamperedWire, OriginalSourceRoot: Path.GetFullPath(fixture.Repository)));
        Assert.Equal(CoverageOperationOutcome.Rejected, imported.Outcome);
        Assert.False(Directory.Exists(importOutput));

        var native = fixture.Native;
        var persistedRaw = TestPathUtils.PathUnder(native[0], "collector.cobertura.xml");
        File.AppendAllText(persistedRaw, "<!-- tampered -->");
        var compositionOutput = TestPathUtils.PathUnder(fixture.Temp.Path, "tampered-raw-composition");
        var composed = await CoverageFanIn.ComposeAsync(fixture.Compose(native, compositionOutput));
        Assert.Equal(CoverageOperationOutcome.Rejected, composed.Outcome);
        Assert.False(Directory.Exists(compositionOutput));
        Assert.Contains("<!-- tampered -->", File.ReadAllText(persistedRaw), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NativeCaptureRejectsMissingOrEmptyRawCollectorBeforeOutputCreation()
    {
        using var fixture = await Fixture.CreateAsync(source);
        var platform = OperatingSystem.IsMacOS() ? "Darwin" : OperatingSystem.IsWindows() ? "Windows" : "Linux";
        var supplement = fixture.Policy.Supplements.Single(x => x.Platform == platform);
        var missingRawOutput = Path.Join(fixture.Temp.Path, "missing-raw");
        var missingRaw = await CoverageFanIn.CaptureAsync(new(fixture.Policy, fixture.Repository,
            missingRawOutput, supplement.Id, CoveragePath: fixture.Report));
        Assert.Equal(CoverageOperationOutcome.Rejected, missingRaw.Outcome);
        Assert.False(Directory.Exists(missingRawOutput));

        var emptyReport = fixture.Temp.WriteFile("producer/empty.xml", "<coverage />");
        var emptyOutput = Path.Join(fixture.Temp.Path, "empty-report");
        var empty = await CoverageFanIn.CaptureAsync(new(fixture.Policy, fixture.Repository,
            emptyOutput, supplement.Id, CoveragePath: fixture.Report, RawCoveragePath: emptyReport));
        Assert.Equal(CoverageOperationOutcome.Rejected, empty.Outcome);
        Assert.False(Directory.Exists(emptyOutput));
    }

    [Fact]
    public async Task NativeCaptureAcceptsEmptyNormalizedCompatibilityInputWhenOriginalCollectorIsValid()
    {
        using var fixture = await Fixture.CreateAsync(source);
        var platform = OperatingSystem.IsMacOS() ? "Darwin" : OperatingSystem.IsWindows() ? "Windows" : "Linux";
        var supplement = fixture.Policy.Supplements.Single(x => x.Platform == platform);
        var compatibility = fixture.Temp.WriteFile("producer/compatibility.xml", "<coverage />");
        var output = Path.Join(fixture.Temp.Path, "raw-owned");

        var result = await CoverageFanIn.CaptureAsync(new(fixture.Policy, fixture.Repository, output, supplement.Id,
            CoveragePath: compatibility, RawCoveragePath: fixture.Report));

        Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
        Assert.True(result.Effects.GenerationCommitted);
        Assert.Equal(File.ReadAllBytes(fixture.Report), File.ReadAllBytes(Path.Join(output, "collector.cobertura.xml")));
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
    }

    [Fact]
    public async Task FreshCaptureCollisionPreservesUnknownDestinationBytes()
    {
        using var fixture = await Fixture.CreateAsync(source);
        var output = fixture.Temp.CreateDirectory("occupied");
        var sentinel = Path.Join(output, "keep.txt");
        File.WriteAllText(sentinel, "owned by caller");

        var result = await CoverageFanIn.CaptureAsync(fixture.PrimaryRequest(output));

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.Equal("owned by caller", File.ReadAllText(sentinel));
        Assert.Single(Directory.EnumerateFiles(output));
    }

    [Fact]
    public async Task OwnedReplacementRefusesProducerInputOverlapAndPreservesPriorGeneration()
    {
        using var fixture = await source.CreatePrimaryReplacementAsync();
        var output = fixture.Primary;
        var before = Snapshot(output);
        var overlapping = fixture.PrimaryRequest(output) with
        {
            CoveragePath = Path.Join(output, "coverage.cobertura.xml"),
            TimingsPath = Path.Join(output, "timings.json"),
            OutputMode = CoverageOutputMode.ReplaceOwned
        };

        var result = await CoverageFanIn.CaptureAsync(overlapping);

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.Equal(before, Snapshot(output));
    }

    [Fact]
    public async Task OwnedReplacementRejectsLinkedManagedFileWithoutChangingOutsideData()
    {
        using var fixture = await source.CreatePrimaryReplacementAsync();
        var output = fixture.Primary;
        var outside = fixture.Temp.CreateDirectory("outside-owned-replacement");
        var sentinel = TestPathUtils.PathUnder(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "outside bytes stay intact");
        var coverage = TestPathUtils.PathUnder(output, "coverage.cobertura.xml");
        File.Delete(coverage);
        TestFileSystem.CreateFileLinkOrSkip(coverage, sentinel);
        var beforeOutput = Snapshot(output);
        var beforeOutside = Snapshot(outside);

        var result = await CoverageFanIn.CaptureAsync(fixture.PrimaryRequest(output) with
        { OutputMode = CoverageOutputMode.ReplaceOwned });

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.Equal(beforeOutput, Snapshot(output));
        Assert.Equal(beforeOutside, Snapshot(outside));
        Assert.Equal("outside bytes stay intact", File.ReadAllText(sentinel));
        Assert.NotNull(new FileInfo(coverage).LinkTarget);
    }

    [Fact]
    public async Task LinkedOutputAncestorIsRejectedAndOutsideSentinelIsPreserved()
    {
        using var fixture = await Fixture.CreateAsync(source);
        var outside = fixture.Temp.CreateDirectory("outside");
        var sentinel = Path.Join(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "preserve outside data");
        var link = Path.Join(fixture.Temp.Path, "linked-parent");
        TestFileSystem.CreateDirectoryLinkOrSkip(link, outside);
        var output = Path.Join(link, "capture");

        var result = await CoverageFanIn.CaptureAsync(fixture.PrimaryRequest(output));

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(Directory.Exists(Path.Join(outside, "capture")));
        Assert.Equal("preserve outside data", File.ReadAllText(sentinel));
    }

    [Fact]
    public async Task CompositionRejectsLinkedOutputParentAndPreservesOutsideSentinel()
    {
        using var fixture = await source.CreateCompositionInputsAsync();
        var native = fixture.Native;
        var outside = fixture.Temp.CreateDirectory("outside-composition");
        var sentinel = TestPathUtils.PathUnder(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "preserve composition neighbor");
        var before = Snapshot(outside);
        var link = TestPathUtils.PathUnder(fixture.Temp.Path, "linked-composition-parent");
        TestFileSystem.CreateDirectoryLinkOrSkip(link, outside);
        var output = TestPathUtils.PathUnder(link, "composition");

        var result = await CoverageFanIn.ComposeAsync(fixture.Compose(native, output));

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(Directory.Exists(output));
        Assert.Equal(before, Snapshot(outside));
        Assert.Equal("preserve composition neighbor", File.ReadAllText(sentinel));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompositionReplacementPreservesModifiedOrUnknownOwnedContents(bool addUnknown)
    {
        using var fixture = await source.CreateComposedAsync();
        var native = fixture.Native;
        if (addUnknown)
            File.WriteAllText(TestPathUtils.PathUnder(fixture.Composed, "caller-owned.txt"), "preserve these bytes");
        else
            File.AppendAllText(TestPathUtils.PathUnder(fixture.Composed, "coverage.cobertura.xml"), "<!-- caller change -->");
        var before = Snapshot(fixture.Composed);

        var result = await CoverageFanIn.ComposeAsync(fixture.Compose(native) with
        { OutputMode = CoverageOutputMode.ReplaceOwned });

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Effects.GenerationCommitted);
        Assert.Equal(before, Snapshot(fixture.Composed));
    }

    [Fact]
    public async Task ChangedCompositionIsRejectedBeforeAcceptancePublishesEitherGate()
    {
        using var fixture = await source.CreateComposedAsync();
        var native = fixture.Native;
        var compositionReport = TestPathUtils.PathUnder(fixture.Composed, "coverage.cobertura.xml");
        File.WriteAllText(compositionReport,
            File.ReadAllText(compositionReport).Replace("hits=\"1\"", "hits=\"0\"", StringComparison.Ordinal));

        var accepted = await CoverageFanIn.AcceptAsync(fixture.Accept(native));

        Assert.Equal(CoverageOperationOutcome.Rejected, accepted.Outcome);
        Assert.False(accepted.Accepted);
        Assert.False(accepted.Verified);
        Assert.False(Directory.Exists(fixture.Accepted));
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "primary-gate.json")));
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "composed-gate.json")));
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string[] Snapshot(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(root, path) + ":" + Hash(File.ReadAllBytes(path)))
        .Order(StringComparer.Ordinal).ToArray();

    /// <summary>Owns the checkout and verified payloads for composition and replacement tests.</summary>
    /// <remarks>The original store closes before any case publishes its own generations.
    /// Fresh capture and import requests still run against their own inputs.</remarks>
    public sealed class PlatformSource() : CoverageFanInTestRepository(
        [("checks/Unit.csproj", "<Project />"), ("checks/Integration.csproj", "<Project />"),
         ("src/Example.cs", "public sealed class Example { }\n")])
    {
        private sealed record Captures(CoverageFanInPolicy Policy, Dictionary<string, byte[]> Primary,
            Dictionary<string, byte[]>[] Native, Dictionary<string, byte[]> Composition);

        private Task<Captures>? _original;

        // This collection serializes access to the process-wide artifact home. Any case can
        // run first, including when a filter selects only one mutation.
        private Task<Captures> Original => _original ??= CaptureAndVerifyAsync();

        /// <summary>Checks the policy, inventory and trust metadata from the original end-to-end run.</summary>
        internal async Task VerifyOriginalAsync()
        {
            var captures = await Original;
            using var manifest = JsonDocument.Parse(captures.Primary["manifest.json"]);
            Assert.Equal(CoveragePolicyEncoding.Digest(captures.Policy),
                manifest.RootElement.GetProperty("policyDigest").GetString());
            Assert.Equal(captures.Policy.Source.Sdk, manifest.RootElement.GetProperty("source").GetProperty("sdk").GetString());
            using var timings = JsonDocument.Parse(captures.Primary["timings.json"]);
            Assert.Equal(captures.Policy.TestProjects.Order(StringComparer.Ordinal),
                timings.RootElement.GetProperty("projects").EnumerateArray()
                    .Select(project => project.GetProperty("project").GetString()).Order(StringComparer.Ordinal));
            var manifests = captures.Native.Select(payload => payload["manifest.json"]);
            Assert.All(manifests, bytes =>
            {
                using var imported = JsonDocument.Parse(bytes);
                Assert.Equal(2, imported.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("TrustedProducer", imported.RootElement.GetProperty("observation").GetString());
            });
        }

        private async Task<Captures> CaptureAndVerifyAsync()
        {
            using var fixture = await Fixture.CreateAsync(this);
            var primary = await fixture.CapturePrimaryAsync();
            var native = await fixture.ImportThreePlatformCapturesAsync(fixture.Policy);

            var composed = await CoverageFanIn.ComposeAsync(fixture.Compose(native));
            Assert.Equal(CoverageOperationOutcome.Succeeded, composed.Outcome);
            Assert.True(composed.Effects.Imported);
            var accepted = await CoverageFanIn.AcceptAsync(fixture.Accept(native));
            Assert.Equal(CoverageOperationOutcome.Succeeded, accepted.Outcome);
            Assert.True(accepted.Accepted);
            Assert.True(accepted.Verified);
            Assert.Equal(CoverageObservation.TrustedProducer, accepted.Observation);
            Assert.Equal(CoverageOperationOutcome.Succeeded,
                (await CoverageFanIn.VerifyAsync(fixture.Verify(native))).Outcome);

            return new(fixture.Policy, CoverageFanInFixture.ReadPayloads(primary),
                native.Select(CoverageFanInFixture.ReadPayloads).ToArray(),
                CoverageFanInFixture.ReadPayloads(fixture.Composed));
        }

        /// <summary>Publishes an owned primary with separate producer inputs for a real replacement attempt.</summary>
        internal async Task<Fixture> CreatePrimaryReplacementAsync()
        {
            var captures = await Original;
            return await CoverageFanInFixture.PrepareAsync(new Fixture(Repository, captures.Policy), row =>
            {
                row.WriteProducerInputs();
                return row.PublishGenerationAsync(row.Policy, row.Primary, "capture", captures.Primary, replace: false);
            });
        }

        /// <summary>Publishes the same first supplement twice so corrupting the sender leaves the receiver intact.</summary>
        internal async Task<Fixture> CreateImportPairAsync()
        {
            var captures = await Original;
            return await CoverageFanInFixture.PrepareAsync(new Fixture(Repository, captures.Policy), async row =>
            {
                foreach (var path in new[] { row.Native[0], row.Receiving })
                    await row.PublishGenerationAsync(row.Policy, path, "capture", captures.Native[0], replace: false, imported: true);
            });
        }

        /// <summary>Publishes four valid inputs into a fresh store for this case only.</summary>
        /// <remarks>The process-state collection runs serially. Finish preparing the shared
        /// payloads before opening the case's artifact home.</remarks>
        internal async Task<Fixture> CreateCompositionInputsAsync()
        {
            var captures = await Original;
            return await CoverageFanInFixture.PrepareAsync(new Fixture(Repository, captures.Policy), async row =>
            {
                await row.PublishGenerationAsync(row.Policy, row.Primary, "capture", captures.Primary, replace: false);
                var native = row.Native;
                Assert.Equal(native.Length, captures.Native.Length);
                for (var i = 0; i < captures.Native.Length; i++)
                    await row.PublishGenerationAsync(row.Policy, native[i], "capture", captures.Native[i], replace: false, imported: true);
            });
        }

        /// <summary>Publishes the verified composition and its exact inputs into a new, private store.</summary>
        /// <remarks>The receipt binds the policy and input manifest hashes. Reuse it only with these
        /// unchanged payloads. Each case gets fresh generation markers and store registrations.</remarks>
        internal async Task<Fixture> CreateComposedAsync()
        {
            var captures = await Original;
            return await CoverageFanInFixture.PrepareAsync(await CreateCompositionInputsAsync(),
                row => row.PublishGenerationAsync(row.Policy, row.Composed, "composition", captures.Composition,
                    replace: false, imported: true));
        }
    }

    /// <summary>Owns one parity case's producer files, published generations and private store.</summary>
    internal sealed class Fixture(string repository, CoverageFanInPolicy policy) : CoverageFanInFixture(repository)
    {
        private const string ReportText = """<coverage lines-covered="1" lines-valid="1" branches-covered="2" branches-valid="2" line-rate="1" branch-rate="1"><packages><package name="Example"><classes><class name="Example" filename="src/Example.cs"><lines><line number="1" hits="1" branch="true" condition-coverage="100% (2/2)"/></lines></class></classes></package></packages></coverage>""";
        internal string Report => TestPathUtils.PathUnder(Temp.Path, "producer", "coverage.xml");
        internal string Timings => TestPathUtils.PathUnder(Temp.Path, "producer", "timings.json");
        internal string Primary => TestPathUtils.PathUnder(Temp.Path, "primary");

        /// <summary>The independent replacement destination for the first portable supplement.</summary>
        internal string Receiving => TestPathUtils.PathUnder(Temp.Path, "receiving-native");

        internal string Composed => TestPathUtils.PathUnder(Temp.Path, "composed");
        internal string Accepted => TestPathUtils.PathUnder(Temp.Path, "accepted");
        internal CoverageFanInPolicy Policy { get; } = policy;

        /// <summary>Paths for republished imports in the policy's supplement order.</summary>
        internal string[] Native => Policy.Supplements.Select(supplement =>
            TestPathUtils.PathUnder(Temp.Path, "import-" + supplement.Id)).ToArray();

        internal static async Task<Fixture> CreateAsync(PlatformSource source)
        {
            var identity = await source.IdentityAsync();
            var fresh = new CoverageFanInPolicy(identity,
                new("local", "issue-897-parity", Guid.NewGuid().ToString("N"), 1),
                ["checks/Unit.csproj", "checks/Integration.csproj"],
                // Each synthetic native capture contains one collector report. Omitting
                // the supplement inventory would require both primary projects.
                [new("native-linux", "Linux", "Category=platform", ["checks/Integration.csproj"]),
                 new("native-windows", "Windows", "Category=platform", ["checks/Integration.csproj"]),
                 new("native-darwin", "Darwin", "Category=platform", ["checks/Integration.csproj"])],
                new(CoverageGateMode.AggregateOnly));
            return await PrepareAsync(new Fixture(source.Repository, fresh), fixture =>
            {
                fixture.WriteProducerInputs();
                return Task.CompletedTask;
            });
        }

        /// <summary>Writes fresh report and timing inputs outside the owned generation.</summary>
        internal void WriteProducerInputs()
        {
            Temp.WriteFile("producer/coverage.xml", ReportText);
            Temp.WriteFile("producer/timings.json", TimingsJson(Policy));
        }

        internal CoverageCaptureRequest PrimaryRequest(string? output = null) =>
            new(Policy, Repository, output ?? Primary, "primary", Report, Timings);

        internal async Task<string> CapturePrimaryAsync()
        {
            var result = await CoverageFanIn.CaptureAsync(PrimaryRequest());
            Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
            return Primary;
        }

        internal async Task<string[]> ImportThreePlatformCapturesAsync(CoverageFanInPolicy policy)
        {
            var paths = new string[policy.Supplements.Count];
            for (var i = 0; i < paths.Length; i++)
            {
                var supplement = policy.Supplements[i];
                paths[i] = await ImportAsync(policy, supplement, WritePortableCapture(policy, supplement), "import-" + supplement.Id);
            }
            return paths;
        }

        internal string WritePortableCapture(CoverageFanInPolicy policy, CoverageSupplement supplement)
        {
            var wire = Temp.CreateDirectory("wire-" + supplement.Id + "-" + policy.Run.Attempt);
            var coverage = Encoding.UTF8.GetBytes(ReportText);
            var digest = Hash(coverage);
            File.WriteAllBytes(TestPathUtils.PathUnder(wire, "coverage.cobertura.xml"), coverage);
            File.WriteAllBytes(TestPathUtils.PathUnder(wire, "collector.cobertura.xml"), coverage);
            var canonical = JsonNode.Parse(Encoding.UTF8.GetString(CoveragePolicyEncoding.CanonicalBytes(policy)))!.AsObject();
            var manifest = new
            {
                schemaVersion = 2,
                producerId = supplement.Id,
                scope = "native",
                sourceRoot = Path.GetFullPath(Repository),
                source = canonical["source"]!.DeepClone(),
                run = canonical["run"]!.DeepClone(),
                policy = canonical.DeepClone(),
                policyDigest = CoveragePolicyEncoding.Digest(policy),
                policyEncoding = "coverage-policy-c14n-1",
                platform = supplement.Platform,
                filter = supplement.Filter,
                observation = "TrustedProducer",
                files = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["coverage.cobertura.xml"] = digest,
                    ["collector.cobertura.xml"] = digest
                }
            };
            File.WriteAllBytes(Path.Join(wire, "manifest.json"), JsonSerializer.SerializeToUtf8Bytes(manifest));
            return wire;
        }

        internal async Task<string> ImportAsync(CoverageFanInPolicy policy, CoverageSupplement supplement,
            string wire, string outputName)
        {
            var output = Path.Join(Temp.Path, outputName);
            var result = await CoverageFanIn.CaptureAsync(new(policy, Repository, output, supplement.Id,
                ImportDirectory: wire, OriginalSourceRoot: Path.GetFullPath(Repository)));
            Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
            Assert.True(result.Effects.Imported);
            Assert.Equal(CoverageObservation.TrustedProducer, result.Observation);
            return output;
        }

        internal CoverageComposeRequest Compose(string[] native, string? output = null) =>
            new(Policy, Repository, Primary, native, output ?? Composed);
        internal CoverageAcceptRequest Accept(string[] native) =>
            new(Policy, Repository, Primary, native, Composed, Accepted);
        internal CoverageVerifyRequest Verify(string[] native) =>
            new(Policy, Repository, Primary, native, Composed, Accepted);

        private static string TimingsJson(CoverageFanInPolicy policy) => JsonSerializer.Serialize(new
        {
            configuration = policy.Source.Configuration,
            coverageDriver = "collector",
            merge = new { exitCode = 0 },
            artifacts = new { coverageFiles = policy.TestProjects.Count },
            projects = policy.TestProjects.Select(project => new
            {
                project,
                exitCode = 0,
                executionStatus = "completed",
                coverageArtifactStatus = "produced"
            })
        });
    }
}
