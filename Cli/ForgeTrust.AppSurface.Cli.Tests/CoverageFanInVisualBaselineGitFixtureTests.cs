using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CliWrap;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Exercises the public v3 workflow against pinned Git objects for screenshot baseline replacements.</summary>
[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-state")]
public sealed class CoverageFanInVisualBaselineGitFixtureTests(
    CoverageFanInVisualBaselineGitFixtureTests.SharedGitRepository template)
    : IClassFixture<CoverageFanInVisualBaselineGitFixtureTests.SharedGitRepository>
{
    private const string VisualBaselineDiffPolicy = "appsurface-visual-baseline-png-v1";
    private const string StrictDiffPolicy = "appsurface-git-patch-v1";
    private const string InitialSource = "public class Example {\n}\n";
    private const string ScreenshotPath =
        "Web/ForgeTrust.RazorWire.IntegrationTests/VisualBaselines/AppSurfaceDocsLight/home-desktop-1440x1000.png";

    private static readonly byte[] OriginalPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC");
    private static readonly byte[] ReplacementPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNgYPgPAAEDAQAIicLsAAAAAElFTkSuQmCC");

    /// <summary>Provides immutable visual-baseline histories and a seed for private checkouts.</summary>
    public sealed class SharedGitRepository : IDisposable
    {
        private readonly TestDirectory _temp = TestDirectory.Create();
        private readonly Lazy<Task<CoverageSourceIdentity>> _source;
        private readonly Lazy<Task<PreparedPatch>> _screenshotOnly;
        private readonly Lazy<Task<PreparedPatch>> _withSource;

        /// <summary>Creates the fixture holder without touching process-wide environment variables.</summary>
        public SharedGitRepository()
        {
            _source = new(InitializeAsync);
            _screenshotOnly = new(() => PreparePatchAsync(changeSource: false));
            _withSource = new(() => PreparePatchAsync(changeSource: true));
        }

        private string Repository => TestPathUtils.PathUnder(_temp.Path, "repo");

        /// <summary>Copies the tiny seed including its index and objects so each case can commit privately.</summary>
        /// <param name="repository">Fresh checkout path under the case's temporary tree.</param>
        /// <returns>The parent identity for the new patch. No remote or hard links are shared.</returns>
        internal async Task<CoverageSourceIdentity> CopyToAsync(string repository)
        {
            var source = await _source.Value;
            TestGitCommandRunner.CopyFixtureRepository(Repository, repository);
            return source;
        }

        /// <summary>Returns a read-only committed history for a common replacement shape.</summary>
        /// <param name="changeSource">Include the measured source edit alongside the screenshot.</param>
        internal Task<PreparedPatch> GetPatchAsync(bool changeSource) =>
            (changeSource ? _withSource : _screenshotOnly).Value;

        private async Task<PreparedPatch> PreparePatchAsync(bool changeSource)
        {
            var repository = TestPathUtils.PathUnder(_temp.Path, changeSource ? "with-source" : "screenshot-only");
            var parent = await CopyToAsync(repository);
            WriteReplacement(repository, changeSource);
            var source = await CommitTrackedChangesAsync(repository);
            var hash = await Fixture.ReadPatchHashAsync(repository, parent.Commit, source.Commit);
            return new(repository, parent.Commit, source, hash);
        }

        private async Task<CoverageSourceIdentity> InitializeAsync()
        {
            _temp.WriteFile(TestPathUtils.RelativePath("repo", "checks/Verification.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            _temp.WriteFile(TestPathUtils.RelativePath("repo", "src/Example.cs"), InitialSource);
            _temp.WriteFile("repo/.gitattributes", "*.png -diff\n");
            var screenshot = TestPathUtils.PathUnder(Repository, ScreenshotPath);
            Directory.CreateDirectory(Path.GetDirectoryName(screenshot)!);
            File.WriteAllBytes(screenshot, OriginalPng);

            await EvidenceGitTestRunner.RunAsync(Repository, "init");
            await EvidenceGitTestRunner.RunAsync(Repository, "add", "-A");
            await EvidenceGitTestRunner.RunIdentityFixtureAsync(Repository, "commit", "-m", "fixture baseline");
            return await CoverageFanInFixtureSource.ReadAsync(Repository);
        }

        /// <inheritdoc />
        public void Dispose() => _temp.Dispose();
    }

    private static void WriteReplacement(string repository, bool changeSource)
    {
        File.WriteAllBytes(TestPathUtils.PathUnder(repository, ScreenshotPath), ReplacementPng);
        if (changeSource)
            File.WriteAllText(TestPathUtils.PathUnder(repository, "src", "Example.cs"),
                "public class Example {\n    public int Added => 1;\n}\n");
    }

    private static async Task<CoverageSourceIdentity> CommitTrackedChangesAsync(string repository)
    {
        await EvidenceGitTestRunner.RunIdentityFixtureAsync(repository, "commit", "--all", "-m",
            "visual baseline and optional source change");
        return await CoverageFanInFixtureSource.ReadAsync(repository);
    }

    /// <summary>Identifies a read-only checkout and its independently computed Git patch hash.</summary>
    /// <param name="Repository">The prepared checkout shared read-only by equivalent cases.</param>
    /// <param name="BaseCommit">The parent commit that defines the expected replacement diff.</param>
    /// <param name="Source">The immutable source identity for the prepared head commit.</param>
    /// <param name="PatchHash">The expected patch hash computed independently from the coverage API.</param>
    internal sealed record PreparedPatch(string Repository, string BaseCommit, CoverageSourceIdentity Source, string PatchHash);

    [Fact]
    public async Task Visual_baseline_and_measured_source_patch_are_accepted_and_verified()
    {
        using var fixture = await Fixture.CreatePreparedAsync(template, changeSource: true);
        fixture.UseVisualBaselinePolicy();
        await fixture.CaptureAsync(Report(sourceLine: 2, hits: 1));
        await fixture.ComposeAsync();
        var patchHash = await fixture.ReadPatchHashAsync();

        var accepted = await CoverageFanIn.AcceptAsync(fixture.AcceptRequest() with
        { ExpectedPatchSha256 = patchHash });

        Assert.Equal(CoverageOperationOutcome.Succeeded, accepted.Outcome);
        Assert.True(accepted.Accepted);
        Assert.True(accepted.Verified);
        AssertMeasured(accepted.PatchApplicability!.Primary.Line, changedLines: 1, measurable: 1, covered: 1);
        AssertMeasured(accepted.PatchApplicability.Composed.Line, changedLines: 1, measurable: 1, covered: 1);
        AssertMeasured(accepted.PatchApplicability.Composed.Branch, changedLines: 1, measurable: 2, covered: 2);
        AssertVisualBaselineRetained(fixture.Accepted, ScreenshotPath);

        var verified = await CoverageFanIn.VerifyAsync(fixture.VerifyRequest());

        Assert.Equal(CoverageOperationOutcome.Succeeded, verified.Outcome);
        Assert.True(verified.Verified);
        Assert.Equal(accepted.PatchApplicability, verified.PatchApplicability);
    }

    [Fact]
    public async Task Screenshot_only_patch_verifies_zero_measured_changes()
    {
        using var fixture = await Fixture.CreatePreparedAsync(template, changeSource: false);
        fixture.UseVisualBaselinePolicy();
        await fixture.CaptureAsync(Report(sourceLine: 1, hits: 1));
        await fixture.ComposeAsync();
        var patchHash = await fixture.ReadPatchHashAsync();

        var accepted = await CoverageFanIn.AcceptAsync(fixture.AcceptRequest() with
        { ExpectedPatchSha256 = patchHash });

        Assert.Equal(CoverageOperationOutcome.Succeeded, accepted.Outcome);
        Assert.True(accepted.Accepted);
        Assert.True(accepted.Verified);
        AssertNotApplicable(accepted.PatchApplicability!.Primary.Line, changedLines: 0);
        AssertNotApplicable(accepted.PatchApplicability.Primary.Branch, changedLines: 0);
        AssertNotApplicable(accepted.PatchApplicability.Composed.Line, changedLines: 0);
        AssertNotApplicable(accepted.PatchApplicability.Composed.Branch, changedLines: 0);
        AssertVisualBaselineRetained(fixture.Accepted, ScreenshotPath);

        var verified = await CoverageFanIn.VerifyAsync(fixture.VerifyRequest());

        Assert.Equal(CoverageOperationOutcome.Succeeded, verified.Outcome);
        Assert.True(verified.Verified);
        AssertNotApplicable(verified.PatchApplicability!.Composed.Line, changedLines: 0);
        AssertNotApplicable(verified.PatchApplicability.Composed.Branch, changedLines: 0);
    }

    [Fact]
    public async Task Visual_baseline_opt_in_keeps_uncovered_text_below_threshold()
    {
        using var fixture = await Fixture.CreatePreparedAsync(template, changeSource: true);
        fixture.UseVisualBaselinePolicy(minPatchLine: 95, minPatchBranch: 85);
        await fixture.PrepareRejectionAsync(Report(sourceLine: 2, hits: 0, aggregateLineCovered: 0, aggregateBranchCovered: 0));
        var patchHash = await fixture.ReadPatchHashAsync();

        var rejected = await CoverageFanIn.AcceptAsync(fixture.AcceptRequest() with
        { ExpectedPatchSha256 = patchHash });

        Assert.Equal(CoverageOperationOutcome.Rejected, rejected.Outcome);
        Assert.False(rejected.Accepted);
        Assert.False(rejected.Verified);
        AssertMeasured(rejected.PatchApplicability!.Composed.Line, changedLines: 1, measurable: 1, covered: 0);
        AssertMeasured(rejected.PatchApplicability.Composed.Branch, changedLines: 1, measurable: 2, covered: 0);
        Assert.Contains(rejected.Diagnostics, diagnostic => diagnostic.Cause == "threshold-failed");
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Accepted, "diff.patch")));
        AssertVisualBaselineRetained(fixture.Accepted, ScreenshotPath);
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Accepted, "acceptance.json")));
    }

    [Fact]
    public async Task Omitted_visual_baseline_selector_keeps_the_strict_v3_diff_default()
    {
        using var fixture = await Fixture.CreatePreparedAsync(template, changeSource: false);
        fixture.UseStrictV3Policy();
        await fixture.PrepareRejectionAsync(Report(sourceLine: 1, hits: 1));
        var patchHash = await fixture.ReadPatchHashAsync();

        var rejected = await CoverageFanIn.AcceptAsync(fixture.AcceptRequest() with
        { ExpectedPatchSha256 = patchHash });

        Assert.Equal(CoverageOperationOutcome.Rejected, rejected.Outcome);
        Assert.False(rejected.Accepted);
        Assert.False(rejected.Verified);
        var diagnostic = Assert.Single(rejected.Diagnostics);
        Assert.Equal(StrictDiffPolicy, diagnostic.Context!["diffPolicyId"]);
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Accepted, "acceptance.json")));
    }

    [Theory]
    [InlineData("add")]
    [InlineData("delete")]
    [InlineData("rename-out")]
    [InlineData("rename-within")]
    public async Task VisualBaselinePolicyRefusesStructuralScreenshotChanges(string operation)
    {
        using var fixture = await Fixture.CreateAsync(template);
        var existing = TestPathUtils.PathUnder(fixture.Repository, ScreenshotPath);
        var sibling = TestPathUtils.PathUnder(Path.GetDirectoryName(existing)!, "another-home.png");
        switch (operation)
        {
            case "add": File.Copy(existing, sibling); break;
            case "delete": File.Delete(existing); break;
            case "rename-out": File.Move(existing, TestPathUtils.PathUnder(fixture.Repository, "other.png")); break;
            case "rename-within": File.Move(existing, sibling); break;
        }
        await fixture.CommitStructuralChangeAsync();
        fixture.UseVisualBaselinePolicy();
        await fixture.PrepareRejectionAsync(Report(sourceLine: 1, hits: 1));

        var result = await CoverageFanIn.AcceptAsync(fixture.AcceptRequest() with
        { ExpectedPatchSha256 = await fixture.ReadPatchHashAsync() });

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
        Assert.Equal("unsupported-diff", Assert.Single(result.Diagnostics).Cause);
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Accepted, "acceptance.json")));
    }

    [Theory]
    [InlineData("diff")]
    [InlineData("diff=custom")]
    public async Task PinnedAttributesForcingTextDiffRejectAcceptance(string attribute)
    {
        using var fixture = await Fixture.CreateAsync(template);
        fixture.Temp.WriteFile("repo/.gitattributes", $"*.cs {attribute}\n");
        await fixture.CommitReplacementAsync(changeSource: true);
        fixture.UseVisualBaselinePolicy();
        await fixture.PrepareRejectionAsync(Report(sourceLine: 2, hits: 1));

        var result = await CoverageFanIn.AcceptAsync(fixture.AcceptRequest() with
        { ExpectedPatchSha256 = await fixture.ReadPatchHashAsync() });

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
        Assert.Equal("unsupported-diff", Assert.Single(result.Diagnostics).Cause);
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Accepted, "acceptance.json")));
    }

    [Fact]
    public async Task ScreenshotListedAsInstrumentedSourceRejectsAcceptance()
    {
        using var fixture = await Fixture.CreatePreparedAsync(template, changeSource: false);
        fixture.UseVisualBaselinePolicy();
        var report = Report(sourceLine: 1, hits: 1).Replace("src/Example.cs", ScreenshotPath, StringComparison.Ordinal);
        await fixture.PrepareRejectionAsync(report);

        var rejected = await CoverageFanIn.AcceptAsync(fixture.AcceptRequest() with
        { ExpectedPatchSha256 = await fixture.ReadPatchHashAsync() });

        Assert.False(rejected.Accepted);
        Assert.Equal("report-invalid", Assert.Single(rejected.Diagnostics).Cause);
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Accepted, "acceptance.json")));
    }

    private static string Report(int sourceLine, int hits, int aggregateLineCovered = 1, int aggregateBranchCovered = 2) => $$"""
        <coverage lines-covered="{{aggregateLineCovered}}" lines-valid="1" branches-covered="{{aggregateBranchCovered}}" branches-valid="2" line-rate="{{aggregateLineCovered}}" branch-rate="{{aggregateBranchCovered / 2}}">
          <packages><package name="Fixture"><classes>
            <class name="Example" filename="src/Example.cs"><lines>
              <line number="{{sourceLine}}" hits="{{hits}}" branch="true" condition-coverage="{{(hits == 0 ? "0" : "100")}}% ({{(hits == 0 ? "0" : "2")}}/2)"/>
            </lines></class>
          </classes></package></packages>
        </coverage>
        """;

    private static void AssertMeasured(CoveragePatchMetricResult metric, int changedLines,
        int measurable, int covered)
    {
        Assert.Equal(CoveragePatchApplicabilityOutcome.Measured, metric.Outcome);
        Assert.Equal("reported-points", metric.Reason);
        Assert.Equal(changedLines, metric.ChangedLines);
        Assert.Equal(measurable, metric.Measurable);
        Assert.Equal(covered, metric.Covered);
        Assert.Equal(measurable == 0 ? null : covered * 100m / measurable, metric.Percent);
    }

    private static void AssertNotApplicable(CoveragePatchMetricResult metric, int changedLines)
    {
        Assert.Equal(CoveragePatchApplicabilityOutcome.NotApplicable, metric.Outcome);
        Assert.Equal("no-reported-patch-points", metric.Reason);
        Assert.Equal(changedLines, metric.ChangedLines);
        Assert.Equal(0, metric.Measurable);
        Assert.Equal(0, metric.Covered);
        Assert.Null(metric.Percent);
    }

    private static void AssertVisualBaselineRetained(string acceptedDirectory, string expectedPath)
    {
        using var metadata = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(acceptedDirectory, "diff-metadata.json")));
        var change = Assert.Single(metadata.RootElement.GetProperty("changes").EnumerateArray(),
            item => item.GetProperty("newPath").GetString() == expectedPath);
        Assert.Equal("modified", change.GetProperty("kind").GetString());
        Assert.Equal(expectedPath, change.GetProperty("oldPath").GetString());
        Assert.Empty(change.GetProperty("addedRanges").EnumerateArray());

        var patch = File.ReadAllText(TestPathUtils.PathUnder(acceptedDirectory, "diff.patch"));
        Assert.Contains(expectedPath, patch, StringComparison.Ordinal);
    }

    private sealed class Fixture(string? repository = null) : CoverageFanInFixture(repository)
    {
        private const string ProjectPath = "checks/Verification.csproj";
        private const string TimingsJson = """{"configuration":"Release","coverageDriver":"collector","merge":{"exitCode":0},"artifacts":{"coverageFiles":1},"projects":[{"project":"checks/Verification.csproj","exitCode":0,"executionStatus":"completed","coverageArtifactStatus":"produced"}]}""";

        internal string Captured => TestPathUtils.PathUnder(Temp.Path, "captured");
        internal string Composed => TestPathUtils.PathUnder(Temp.Path, "composed");
        internal string Accepted => TestPathUtils.PathUnder(Temp.Path, "accepted");
        internal string ReportPath => TestPathUtils.PathUnder(Temp.Path, "producer", "coverage.xml");
        internal string TimingsPath => TestPathUtils.PathUnder(Temp.Path, "producer", "timings.json");
        internal string BaseCommit { get; private set; } = null!;
        internal CoverageFanInPolicy Policy { get; private set; } = null!;
        private string? _preparedHash;

        /// <summary>Uses an immutable replacement history with a case-private artifact store.</summary>
        internal static async Task<Fixture> CreatePreparedAsync(SharedGitRepository template, bool changeSource)
        {
            var patch = await template.GetPatchAsync(changeSource);
            return await PrepareAsync(new Fixture(patch.Repository), fixture =>
            {
                fixture.Initialize(patch.Source, patch.BaseCommit);
                fixture._preparedHash = patch.PatchHash;
                return Task.CompletedTask;
            });
        }

        internal static Task<Fixture> CreateAsync(SharedGitRepository template) =>
            PrepareAsync(new Fixture(), async fixture =>
            {
                var source = await template.CopyToAsync(fixture.Repository);
                fixture.Initialize(source, source.Commit);
            });

        private void Initialize(CoverageSourceIdentity source, string baseCommit)
        {
            Temp.WriteFile(TestPathUtils.RelativePath("producer", "coverage.xml"), string.Empty);
            Temp.WriteFile(TestPathUtils.RelativePath("producer", "timings.json"), TimingsJson);
            BaseCommit = baseCommit;
            Policy = new(source,
                new("local", "visual-baseline-tests", Guid.NewGuid().ToString("N"), 1),
                [ProjectPath], [], new(CoverageGateMode.AggregateOnly));
        }

        internal void UseVisualBaselinePolicy(decimal minPatchLine = 95, decimal minPatchBranch = 85) =>
            UseV3Policy(VisualBaselineDiffPolicy, minPatchLine, minPatchBranch);

        internal void UseStrictV3Policy() => UseV3Policy(null, minPatchLine: 95, minPatchBranch: 85);

        private void UseV3Policy(string? diffPolicyId, decimal minPatchLine, decimal minPatchBranch)
        {
            Policy = Policy with
            {
                ContractVersion = 3,
                ReportProfileId = "coverlet-collector-cobertura-v1",
                DiffPolicyId = diffPolicyId,
                Gate = new(CoverageGateMode.AggregateAndPatch, MinLine: 0, MinBranch: 0,
                    MinPatchLine: minPatchLine, MinPatchBranch: minPatchBranch, DiffBase: BaseCommit)
            };
        }

        internal async Task CommitReplacementAsync(bool changeSource)
        {
            Assert.Null(_preparedHash);
            WriteReplacement(Repository, changeSource);
            Policy = Policy with { Source = await CommitTrackedChangesAsync(Repository) };
        }

        internal async Task CommitStructuralChangeAsync()
        {
            Assert.Null(_preparedHash);
            // Only structural cases can introduce paths that commit --all would miss.
            await EvidenceGitTestRunner.RunAsync(Repository, "add", "-A");
            Policy = Policy with { Source = await CommitTrackedChangesAsync(Repository) };
        }

        internal async Task CaptureAsync(string report)
        {
            await File.WriteAllTextAsync(ReportPath, report);
            var result = await CoverageFanIn.CaptureAsync(new(Policy, Repository, Captured, "primary",
                ReportPath, TimingsPath));
            Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
        }

        internal async Task ComposeAsync()
        {
            var result = await CoverageFanIn.ComposeAsync(new(Policy, Repository, Captured, [], Composed));
            Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
        }

        /// <summary>Produces real capture and composition inputs for a public acceptance rejection.</summary>
        /// <remarks>Only the identity probes during setup can share answers. The checkout is fixed,
        /// all artifacts live outside it and acceptance starts with a fresh, live runner.</remarks>
        internal async Task PrepareRejectionAsync(string report)
        {
            await File.WriteAllTextAsync(ReportPath, report);
            var expected = CoveragePolicyEncoding.CreateExpected(Policy);
            var queries = new VisualBaselineQueries();
            var writers = CoverageTextWriters.Create(TextWriter.Null, TextWriter.Null);

            await PublishAsync("capture", new(expected, Repository, Captured,
                CoveragePath: ReportPath, TimingsPath: TimingsPath));
            await PublishAsync("compose", new(expected, Repository, Composed,
                PrimaryCaptureDirectory: Captured, SupplementaryCaptureDirectories: []));

            async Task PublishAsync(string operation, CoverageFanInEngineRequest request)
            {
                var result = await CoverageFanInEngine.ExecuteAsync(operation, request with { IdentityRunner = queries },
                    writers, CancellationToken.None);
                Assert.Equal("Succeeded", result.Outcome);
                Assert.True(result.Committed);
                // Git version, configuration, metadata, HEAD, status, index and SDK version.
                Assert.Equal(7, queries.Launches);
            }
        }

        internal CoverageAcceptRequest AcceptRequest() => new(Policy, Repository, Captured, [], Composed, Accepted);

        internal CoverageVerifyRequest VerifyRequest() => new(Policy, Repository, Captured, [], Composed, Accepted);

        internal Task<string> ReadPatchHashAsync() => _preparedHash is { } hash
            ? Task.FromResult(hash)
            : ReadPatchHashAsync(Repository, Policy.Gate.DiffBase!, Policy.Source.Commit);

        /// <summary>Computes the expected patch hash with an independent Git invocation.</summary>
        internal static async Task<string> ReadPatchHashAsync(string repository, string baseCommit, string head)
        {
            var nullDevice = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            var args = new List<string>
            {
                "--no-pager", "--no-replace-objects", "-c", "core.fsmonitor=false", "-c", "core.quotePath=true",
                "-c", "core.attributesFile=" + nullDevice, "-c", "diff.renames=true", "-c", "diff.renameLimit=1000",
                "-c", "diff.orderFile=" + nullDevice, "-c", "diff.mnemonicPrefix=false", "-c", "diff.noprefix=false",
                "-c", "diff.suppressBlankEmpty=false", "diff", "--no-color", "--no-ext-diff", "--no-textconv",
                "--no-relative", "--no-renames", "--find-renames=50%", "--no-rename-empty", "-l1000",
                "--diff-algorithm=myers", "--no-indent-heuristic", "--ignore-submodules=none", "--submodule=short",
                "--patch", "--unified=0", "--inter-hunk-context=0", "--full-index", "--src-prefix=a/",
                "--dst-prefix=b/", "--output-indicator-new=+", "--output-indicator-old=-",
                "--output-indicator-context= ", baseCommit, head, "--"
            };
            // The expected patch is an independent Git invocation against the committed attributes.
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var environment = Environment.GetEnvironmentVariables().Keys.Cast<string>()
                .Where(name => name.StartsWith("GIT_", comparison))
                .ToDictionary(name => name, _ => (string?)null, StringComparer.Ordinal);

            environment["GIT_CONFIG_NOSYSTEM"] = "1";
            environment["GIT_CONFIG_GLOBAL"] = nullDevice;
            environment["GIT_CONFIG_SYSTEM"] = nullDevice;
            environment["GIT_ATTR_NOSYSTEM"] = "1";
            environment["GIT_ATTR_SOURCE"] = head;
            environment["GIT_TERMINAL_PROMPT"] = "0";
            environment["GIT_OPTIONAL_LOCKS"] = "0";
            environment["GIT_NO_LAZY_FETCH"] = "1";
            environment["LC_ALL"] = "C";
            environment["LANG"] = "C";
            using var output = new MemoryStream();
            using var error = new MemoryStream();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await CliWrap.Cli.Wrap("git")
                .WithWorkingDirectory(repository)
                .WithArguments(args)
                .WithEnvironmentVariables(environment)
                .WithStandardOutputPipe(PipeTarget.ToStream(output))
                .WithStandardErrorPipe(PipeTarget.ToStream(error))
                .WithValidation(CommandResultValidation.None)
                .ExecuteAsync(timeout.Token);
            Assert.True(result.ExitCode == 0, Encoding.UTF8.GetString(error.ToArray()));
            return Convert.ToHexStringLower(SHA256.HashData(output.ToArray()));
        }
    }
}
