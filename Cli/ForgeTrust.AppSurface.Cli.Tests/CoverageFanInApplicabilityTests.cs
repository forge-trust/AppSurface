using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-native")]
public sealed class CoverageFanInApplicabilityTests(
    CoverageFanInApplicabilityTests.SourcePatch sourcePatch,
    CoverageFanInApplicabilityTests.Sha1Baseline baseline,
    CoverageFanInApplicabilityTests.Sha256Baseline sha256)
    : IClassFixture<CoverageFanInApplicabilityTests.SourcePatch>,
      IClassFixture<CoverageFanInApplicabilityTests.Sha1Baseline>,
      IClassFixture<CoverageFanInApplicabilityTests.Sha256Baseline>
{
    [Fact]
    public async Task V2ManifestOnlyDiffRefusesWhenPrimaryAndComposedHaveNoChangedLineMeasurements()
    {
        // Hand-authored v3 oracle for this one-line Git diff: all four primary/composed
        // line/branch metrics have changed=1, measurable=0, covered=0, percent=null.
        using var fixture = await baseline.OpenAsync(Patch.Manifest);
        await fixture.CapturePrimaryAsync(Report(aggregateClasses: 1));
        await fixture.ComposeAsync([]);
        var diff = await fixture.ReadDiffAsync();
        Assert.Single(AddedLines(diff));
        Assert.Contains("+enabled=true", diff, StringComparison.Ordinal);

        var primary = await fixture.EvaluatePatchAsync(
            Path.Join(fixture.PrimaryCapture, "coverage.cobertura.xml"), diff);
        var composedPrimary = await fixture.EvaluatePatchAsync(
            Path.Join(fixture.Composed, "primary-paths.cobertura.xml"), diff);
        var composed = await fixture.EvaluatePatchAsync(
            Path.Join(fixture.Composed, "coverage.cobertura.xml"), diff);
        AssertV2EmptyPatchMetric(primary, changedLines: 1);
        AssertV2EmptyPatchMetric(composedPrimary, changedLines: 1);
        AssertV2EmptyPatchMetric(composed, changedLines: 1);

        var result = await fixture.AcceptAsync([], diff);

        AssertV2PositivePrimaryLineRefusal(result);
        Assert.False(Directory.Exists(fixture.Accepted));
    }

    [Fact]
    public async Task V2SyntheticNativeCaptureCannotReplaceTheRequiredPrimaryChangedLineMeasurement()
    {
        // Hand-authored v3 oracle: primary line/branch are N/A; composed line is 1/1 and
        // branch is 2/2. Primary aggregate points remain valid and nonzero.
        using var fixture = await Fixture.CreateAsync(sourcePatch);
        await fixture.ComposeWithSyntheticNativeAsync(
            primaryReport: Report(aggregateClasses: 1),
            nativeReport: Report(changedLine: ReportedLine.BothBranchesHit));
        var diff = await fixture.ReadDiffAsync();
        Assert.Single(AddedLines(diff));
        Assert.Contains("+++ b/src/Example.cs", diff, StringComparison.Ordinal);

        var primary = await fixture.EvaluatePatchAsync(
            Path.Join(fixture.PrimaryCapture, "coverage.cobertura.xml"), diff);
        var composed = await fixture.EvaluatePatchAsync(
            Path.Join(fixture.Composed, "coverage.cobertura.xml"), diff);
        AssertV2EmptyPatchMetric(primary, changedLines: 1);
        Assert.Equal(1, composed.PatchLineCoverage!.MeasurableLines);
        Assert.Equal(1, composed.PatchLineCoverage.CoveredLines);
        Assert.Equal(100m, composed.PatchLineCoverage.Percent);
        Assert.Equal(2, composed.PatchBranchCoverage!.MeasurableBranches);
        Assert.Equal(2, composed.PatchBranchCoverage.CoveredBranches);
        Assert.Equal(100m, composed.PatchBranchCoverage.Percent);
        Assert.True(composed.Passed);

        var result = await fixture.AcceptAsync([fixture.NativeCapture], diff);

        AssertV2PositivePrimaryLineRefusal(result);
        Assert.False(Directory.Exists(fixture.Accepted));
    }

    [Fact]
    public async Task V2BranchlessChangedLinePassesWithTheExistingZeroBranchHundredPercentConvention()
    {
        using var fixture = await Fixture.CreateAsync(sourcePatch);
        await fixture.CapturePrimaryAsync(Report(aggregateClasses: 1, changedLine: ReportedLine.BranchlessHit));
        await fixture.ComposeAsync([]);
        var diff = await fixture.ReadDiffAsync();

        var primary = await fixture.EvaluatePatchAsync(
            Path.Join(fixture.PrimaryCapture, "coverage.cobertura.xml"), diff);
        Assert.Equal(1, primary.PatchLineCoverage!.MeasurableLines);
        Assert.Equal(1, primary.PatchLineCoverage.CoveredLines);
        Assert.Equal(100m, primary.PatchLineCoverage.Percent);
        Assert.Equal(0, primary.PatchBranchCoverage!.MeasurableBranches);
        Assert.Equal(0, primary.PatchBranchCoverage.CoveredBranches);
        Assert.Equal(100m, primary.PatchBranchCoverage.Percent);

        var result = await fixture.AcceptAsync([], diff);

        Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
        Assert.True(result.Accepted);
        Assert.True(result.Verified);
        Assert.Equal("PatchAccepted", result.PatchOutcome);
        using (var primaryGate = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "primary-gate.json"))))
            AssertV2BranchlessMetrics(primaryGate.RootElement);
        using (var composedGate = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "composed-gate.json"))))
            AssertV2BranchlessMetrics(composedGate.RootElement);

        var beforeVerify = Snapshot(fixture.Accepted);
        var verified = await CoverageFanIn.VerifyAsync(fixture.VerifyRequest([]));
        Assert.Equal(CoverageOperationOutcome.Succeeded, verified.Outcome);
        Assert.True(verified.Verified);
        Assert.False(verified.Accepted);
        Assert.False(verified.Effects.OutputCreated);
        Assert.False(verified.Effects.GenerationCommitted);
        Assert.Equal(beforeVerify, Snapshot(fixture.Accepted));
    }

    [Theory]
    [InlineData("sha1")]
    [InlineData("sha256")]
    public async Task V3ManifestOnlyDiffAcceptsFourNotApplicableMetricsAndVerifiesReadOnly(string objectFormat)
    {
        // Applicability describes admitted report measurements; silent omissions can also yield N/A or a mixed pass.
        using var fixture = objectFormat switch
        {
            "sha1" => await baseline.OpenAsync(Patch.Manifest),
            "sha256" => await Fixture.CreatePrivateAsync(sha256),
            _ => throw new ArgumentOutOfRangeException(nameof(objectFormat))
        };
        if (objectFormat == "sha256") await fixture.SelectManifestOnlyPatchAsync();
        Assert.Equal(objectFormat == "sha1" ? 40 : 64, fixture.Policy.Source.Commit.Length);
        fixture.UseV3Contract();
        await fixture.CapturePrimaryAsync(Report(aggregateClasses: 1));
        await fixture.ComposeAsync([]);
        var input = await fixture.ReadV3DiffAsync();
        var parsed = CoverageFanInDiffParser.Parse(input);
        Assert.Single(parsed);
        Assert.Single(parsed[0].AddedRanges);
        Assert.Single(AddedLines(Encoding.UTF8.GetString(input.Patch)));

        var result = await fixture.AcceptV3Async([], Hash(input.Patch));

        AssertV3Accepted(result);
        var applicability = Assert.IsType<CoveragePatchApplicability>(result.PatchApplicability);
        AssertV3NotApplicable(applicability.Primary.Line, changedLines: 1);
        AssertV3NotApplicable(applicability.Primary.Branch, changedLines: 1);
        AssertV3NotApplicable(applicability.Composed.Line, changedLines: 1);
        AssertV3NotApplicable(applicability.Composed.Branch, changedLines: 1);
        AssertValidNonzeroPrimaryAggregate(fixture);
        await AssertV3ReadOnlyVerifyAsync(fixture, [], result);
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(4, false)]
    public async Task V3ChargesCanonicalPrimaryOnceAndStillEnforcesTheCombinedRecordLimit(int limit, bool fits)
    {
        using var fixture = await Fixture.CreateAsync(sourcePatch);
        fixture.UseV3Contract();
        fixture.SetRecordLimit(limit);

        // One primary line, one raw and one projected native line, then two composed lines.
        // The absolute primary filename needs normalization before the projection can be reused.
        var primary = XDocument.Parse(Report(aggregateClasses: 1));
        var root = CoverageRunOutputLease.NormalizePlatformPath(fixture.Repository);
        var filename = TestPathUtils.PathUnder(root, "src", "Aggregate.cs");
        primary.Descendants("class").Single().SetAttributeValue("filename", filename);
        primary.Root!.AddFirst(new XElement("sources", new XElement("source", root)));
        await fixture.CaptureWithSyntheticNativeAsync(primary.ToString(), Report(changedLine: ReportedLine.BothBranchesHit));

        var result = await CoverageFanIn.ComposeAsync(new(fixture.Policy, fixture.Repository, fixture.PrimaryCapture,
            [fixture.NativeCapture], fixture.Composed));
        if (!fits)
        {
            Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal("ASCOV302", diagnostic.Code);
            Assert.Equal("limit-exceeded", diagnostic.Cause);
            Assert.False(Directory.Exists(fixture.Composed));
            return;
        }

        Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
        Assert.Equal(limit, result.Accounting!.LineRecords);
        var captured = TestPathUtils.PathUnder(fixture.PrimaryCapture, "coverage.cobertura.xml");
        var normalized = TestPathUtils.PathUnder(fixture.Composed, "primary-paths.cobertura.xml");
        Assert.Equal(File.ReadAllBytes(captured), File.ReadAllBytes(normalized));
        Assert.Equal("src/Aggregate.cs", XDocument.Load(normalized).Descendants("class").Single().Attribute("filename")!.Value);
        var accepted = await fixture.AcceptV3Async([fixture.NativeCapture]);
        AssertV3Accepted(accepted);
        Assert.Equal(limit, accepted.Accounting!.LineRecords);
        await AssertV3ReadOnlyVerifyAsync(fixture, [fixture.NativeCapture], accepted);
    }

    [Fact]
    public async Task V3RejectsDifferentPrimaryFactsEvenWhenTheProjectionAndReceiptAgree()
    {
        using var fixture = await Fixture.CreateAsync(sourcePatch);
        fixture.UseV3Contract();
        await fixture.PrepareRejectionAsync(Report(aggregateClasses: 1, changedLine: ReportedLine.BothBranchesHit));
        await fixture.ReplacePrimaryProjectionAsync(Report(aggregateClasses: 1, changedLine: ReportedLine.Missed));

        var result = await fixture.AcceptV3Async([]);

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.Equal("ASCOV302", Assert.Single(result.Diagnostics).Code);
        // Two records in each of the capture, the composition and the distinct primary projection.
        Assert.Equal(6, result.Accounting!.LineRecords);
        Assert.False(Directory.Exists(fixture.Accepted));
    }

    [Fact]
    public async Task V3SyntheticNativeCaptureAddsComposedMeasurementsWhilePrimaryRemainsNotApplicable()
    {
        using var fixture = await Fixture.CreateAsync(sourcePatch);
        fixture.UseV3Contract();
        await fixture.ComposeWithSyntheticNativeAsync(
            primaryReport: Report(aggregateClasses: 1),
            nativeReport: Report(changedLine: ReportedLine.BothBranchesHit));
        var input = await fixture.ReadV3DiffAsync();
        Assert.Single(CoverageFanInDiffParser.Parse(input).Single().AddedRanges);

        var result = await fixture.AcceptV3Async([fixture.NativeCapture], Hash(input.Patch));

        AssertV3Accepted(result);
        var applicability = Assert.IsType<CoveragePatchApplicability>(result.PatchApplicability);
        AssertV3NotApplicable(applicability.Primary.Line, changedLines: 1);
        AssertV3NotApplicable(applicability.Primary.Branch, changedLines: 1);
        AssertV3Measured(applicability.Composed.Line, changedLines: 1, measurable: 1, covered: 1, percent: 100m);
        AssertV3Measured(applicability.Composed.Branch, changedLines: 1, measurable: 2, covered: 2, percent: 100m);
        AssertValidNonzeroPrimaryAggregate(fixture);
        await AssertV3ReadOnlyVerifyAsync(fixture, [fixture.NativeCapture], result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V3FixtureOnlyPushRetainsNativeWorkerHitsForAnOlderComparison(bool compareToOlderBase)
    {
        using var fixture = await baseline.OpenAsync(Patch.Replay);
        var workerCommit = Assert.IsType<string>(fixture.WorkerCommit);
        var comparison = compareToOlderBase ? fixture.BaseCommit : workerCommit;
        fixture.UseV3Contract(comparison);
        await fixture.ComposeWorkerAsync(nativeLine: ReportedLine.BothBranchesHit);

        var result = await fixture.AcceptV3Async([fixture.NativeCapture]);

        AssertV3Accepted(result);
        using var metadata = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(fixture.Accepted, "diff-metadata.json")));
        Assert.Equal(comparison, metadata.RootElement.GetProperty("requestedBaseCommit").GetString());
        Assert.Equal(comparison, metadata.RootElement.GetProperty("mergeBaseCommit").GetString());
        Assert.Equal(fixture.Policy.Source.Commit, metadata.RootElement.GetProperty("headCommit").GetString());
        var metrics = Assert.IsType<CoveragePatchApplicability>(result.PatchApplicability);
        if (compareToOlderBase)
        {
            AssertV3Measured(metrics.Primary.Line, changedLines: 2, measurable: 1, covered: 0, percent: 0m);
            AssertV3Measured(metrics.Primary.Branch, changedLines: 2, measurable: 2, covered: 1, percent: 50m);
            AssertV3Measured(metrics.Composed.Line, changedLines: 2, measurable: 1, covered: 1, percent: 100m);
            AssertV3Measured(metrics.Composed.Branch, changedLines: 2, measurable: 2, covered: 2, percent: 100m);
        }
        else
        {
            AssertV3NotApplicable(metrics.Primary.Line, changedLines: 1);
            AssertV3NotApplicable(metrics.Primary.Branch, changedLines: 1);
            AssertV3NotApplicable(metrics.Composed.Line, changedLines: 1);
            AssertV3NotApplicable(metrics.Composed.Branch, changedLines: 1);
        }
        AssertValidNonzeroPrimaryAggregate(fixture);
        await AssertV3ReadOnlyVerifyAsync(fixture, [fixture.NativeCapture], result);
    }

    [Theory]
    [InlineData("codecov", 0)]
    [InlineData("measurable", 1)]
    public async Task V3WorkerPatchRejectsABranchMissedByBothPrimaryAndNativeTests(string mode, int coveredLines)
    {
        using var fixture = await baseline.OpenAsync(Patch.Worker);
        fixture.UseV3Contract();
        // Measurable mode credits the partial line so only the branch threshold can reject the patch.
        fixture.UsePatchLineMode(mode);
        await fixture.ComposeWorkerAsync(nativeLine: ReportedLine.OneBranchHit, prepareRejection: true);

        var result = await fixture.AcceptV3Async([fixture.NativeCapture]);

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted);
        Assert.Equal("ASCOV307", Assert.Single(result.Diagnostics).Code);
        AssertValidNonzeroPrimaryAggregate(fixture);
        Assert.Equal(85m, fixture.Policy.Gate.MinPatchBranch);
        var metrics = Assert.IsType<CoveragePatchApplicability>(result.PatchApplicability);
        AssertV3Measured(metrics.Composed.Line, changedLines: 1, measurable: 1,
            covered: coveredLines, percent: coveredLines * 100m);
        AssertV3Measured(metrics.Composed.Branch, changedLines: 1, measurable: 2, covered: 1, percent: 50m);
    }

    [Fact]
    public async Task V3BranchlessChangedLineIsMeasuredAndReadOnlyVerifyRejectsForgedNonApplicability()
    {
        using var fixture = await Fixture.CreateAsync(sourcePatch);
        fixture.UseV3Contract();
        await fixture.CapturePrimaryAsync(Report(aggregateClasses: 1, changedLine: ReportedLine.BranchlessHit));
        await fixture.ComposeAsync([]);

        var accepted = await fixture.AcceptV3Async([]);

        AssertV3Accepted(accepted);
        var applicability = Assert.IsType<CoveragePatchApplicability>(accepted.PatchApplicability);
        AssertV3Measured(applicability.Primary.Line, changedLines: 1, measurable: 1, covered: 1, percent: 100m);
        AssertV3NotApplicable(applicability.Primary.Branch, changedLines: 1);
        AssertV3Measured(applicability.Composed.Line, changedLines: 1, measurable: 1, covered: 1, percent: 100m);
        AssertV3NotApplicable(applicability.Composed.Branch, changedLines: 1);
        await AssertV3ReadOnlyVerifyAsync(fixture, [], accepted);

        // Republish the verified generation with every dependent hash recomputed.
        await fixture.ForgeComposedLineAsNotApplicableAndRepublishAsync();
        var beforeVerify = Snapshot(fixture.Accepted);

        var result = await CoverageFanIn.VerifyAsync(fixture.VerifyRequest([]));

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
        Assert.False(result.Effects.OutputCreated);
        Assert.False(result.Effects.GenerationCommitted);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("ASCOV302", diagnostic.Code);
        Assert.Equal("applicability-mismatch", diagnostic.Cause);
        Assert.Equal(beforeVerify, Snapshot(fixture.Accepted));
    }

    [Fact]
    public async Task V3NotApplicablePatchCannotOverrideAFailedPrimaryAggregateGate()
    {
        using var fixture = await baseline.OpenAsync(Patch.Manifest);
        fixture.UseV3Contract();
        await fixture.PrepareRejectionAsync(Report(aggregateClasses: 1, changedLine: ReportedLine.Missed));

        var result = await fixture.AcceptV3Async([]);

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
        var metrics = Assert.IsType<CoveragePatchApplicability>(result.PatchApplicability);
        AssertV3NotApplicable(metrics.Primary.Line, 1);
        AssertV3NotApplicable(metrics.Composed.Branch, 1);
        Assert.Equal("threshold-failed", Assert.Single(result.Diagnostics).Cause);
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "rejection.json")));
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "acceptance.json")));
        using var primaryGate = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "primary-gate.json")));
        using var composedGate = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "composed-gate.json")));
        Assert.False(primaryGate.RootElement.GetProperty("passed").GetBoolean());
        Assert.True(composedGate.RootElement.GetProperty("passed").GetBoolean());
    }

    [Theory]
    [InlineData("measurable", true)]
    [InlineData("codecov", false)]
    public async Task V3PartiallyCoveredReportedBranchKeepsVersionedPatchLineMode(string mode, bool accepted)
    {
        using var fixture = await Fixture.CreateAsync(sourcePatch);
        fixture.UseV3Contract();
        fixture.UsePatchLineMode(mode, minPatchBranch: 0);
        await fixture.PreparePrimaryAsync(Report(aggregateClasses: PassingAggregateClasses,
            changedLine: ReportedLine.OneBranchHit), expectRejection: !accepted);

        var result = await fixture.AcceptV3Async([]);

        Assert.Equal(accepted, result.Accepted);
        Assert.Equal(accepted, result.Verified);
        Assert.Equal(accepted ? CoverageOperationOutcome.Succeeded : CoverageOperationOutcome.Rejected, result.Outcome);
        var metrics = Assert.IsType<CoveragePatchApplicability>(result.PatchApplicability);
        AssertV3Measured(metrics.Composed.Line, 1, 1, accepted ? 1 : 0, accepted ? 100m : 0m);
        AssertV3Measured(metrics.Composed.Branch, 1, 2, 1, 50m);
        Assert.Equal(accepted, File.Exists(Path.Join(fixture.Accepted, "acceptance.json")));
        Assert.Equal(!accepted, File.Exists(Path.Join(fixture.Accepted, "rejection.json")));
        if (accepted) await AssertV3ReadOnlyVerifyAsync(fixture, [], result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V3AggregateOnlyAcceptanceWritesOnlyAggregateEvidenceAndReplaysReadOnly(bool passes)
    {
        using var fixture = await Fixture.OpenBaselineAsync(baseline);
        fixture.UseV3AggregateOnlyContract();
        await fixture.PreparePrimaryAsync(Report(aggregateClasses: 1,
            changedLine: passes ? ReportedLine.BothBranchesHit : ReportedLine.Missed), expectRejection: !passes);

        var result = await fixture.AcceptAggregateOnlyV3Async();

        Assert.Equal(passes ? CoverageOperationOutcome.Succeeded : CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.Equal(passes, result.Accepted);
        Assert.Equal(passes, result.Verified);
        Assert.Equal(passes ? "PatchNotRequested" : "NotEvaluated", result.PatchOutcome);
        Assert.Null(result.PatchApplicability);
        Assert.True(result.Effects.GenerationCommitted);
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "primary-gate.json")));
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "composed-gate.json")));
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "patch-applicability.json")));
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "diff.patch")));
        if (passes)
        {
            var compositionReceipt = await File.ReadAllBytesAsync(TestPathUtils.PathUnder(fixture.Composed, "verification.json"));
            using var acceptanceReceipt = JsonDocument.Parse(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(fixture.Accepted, "acceptance.json")));
            Assert.Equal(Hash(compositionReceipt), acceptanceReceipt.RootElement.GetProperty("compositionReceiptSha256").GetString());
            Assert.False(File.Exists(Path.Join(fixture.Accepted, "rejection.json")));
            using var gate = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "primary-gate.json")));
            Assert.True(gate.RootElement.GetProperty("passed").GetBoolean());
            var beforeVerify = Snapshot(fixture.Accepted);

            var verified = await CoverageFanIn.VerifyAsync(fixture.VerifyRequest([]));

            Assert.Equal(CoverageOperationOutcome.Succeeded, verified.Outcome);
            Assert.True(verified.Verified);
            Assert.False(verified.Accepted);
            Assert.Equal("PatchNotRequested", verified.PatchOutcome);
            Assert.Null(verified.PatchApplicability);
            Assert.False(verified.Effects.OutputCreated);
            Assert.False(verified.Effects.GenerationCommitted);
            Assert.Equal(beforeVerify, Snapshot(fixture.Accepted));
        }
        else
        {
            Assert.False(File.Exists(Path.Join(fixture.Accepted, "acceptance.json")));
            Assert.True(File.Exists(Path.Join(fixture.Accepted, "rejection.json")));
            using var gate = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "primary-gate.json")));
            Assert.False(gate.RootElement.GetProperty("passed").GetBoolean());
            using var rejection = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "rejection.json")));
            Assert.Equal("gate-failed", rejection.RootElement.GetProperty("reason").GetString());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V3NoAddedLinesAndExactEmptyDiffShapesAreAcceptedAsNotApplicable(bool empty)
    {
        using var fixture = empty ? await Fixture.OpenBaselineAsync(baseline) : await Fixture.CreatePrivateAsync(baseline);
        if (!empty) await fixture.SelectNoAddedLinesPatchAsync();
        fixture.UseV3Contract();
        await fixture.CapturePrimaryAsync(Report(aggregateClasses: 1));
        await fixture.ComposeAsync([]);

        var result = await fixture.AcceptV3Async([]);

        AssertV3Accepted(result);
        var applicability = Assert.IsType<CoveragePatchApplicability>(result.PatchApplicability);
        AssertV3NotApplicable(applicability.Primary.Line, changedLines: 0);
        AssertV3NotApplicable(applicability.Primary.Branch, changedLines: 0);
        AssertV3NotApplicable(applicability.Composed.Line, changedLines: 0);
        AssertV3NotApplicable(applicability.Composed.Branch, changedLines: 0);
        using var metadata = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(fixture.Accepted, "diff-metadata.json")));
        Assert.Equal(empty, metadata.RootElement.GetProperty("empty").GetBoolean());
        Assert.Equal(fixture.BaseCommit, metadata.RootElement.GetProperty("requestedBaseCommit").GetString());
        Assert.Equal(fixture.BaseCommit, metadata.RootElement.GetProperty("mergeBaseCommit").GetString());
        Assert.Equal(fixture.Policy.Source.Commit, metadata.RootElement.GetProperty("headCommit").GetString());
        var changes = metadata.RootElement.GetProperty("changes").EnumerateArray().ToArray();
        if (empty)
            Assert.Empty(changes);
        else
        {
            // No added ranges is different from an empty patch. All three records must
            // survive acceptance and independent replay, irrespective of Git's path order.
            Assert.Equal(3, changes.Length);
            AssertChange("deleted", "src/Retired.cs", null);
            AssertChange("renamed", "src/Example.cs", "docs/Example.cs");
            AssertChange("added", null, "docs/Empty.cs");
        }
        await AssertV3ReadOnlyVerifyAsync(fixture, [], result);

        void AssertChange(string kind, string? oldPath, string? newPath)
        {
            var change = Assert.Single(changes, item => item.GetProperty("kind").GetString() == kind);
            Assert.Equal(oldPath, change.GetProperty("oldPath").GetString());
            Assert.Equal(newPath, change.GetProperty("newPath").GetString());
            Assert.Empty(change.GetProperty("addedRanges").EnumerateArray());
        }
    }

    [Fact]
    public async Task V3UncoveredReportedPointIsMeasuredAndRetainedAsNumericGateRejection()
    {
        using var fixture = await Fixture.CreateAsync(sourcePatch);
        fixture.UseV3Contract();
        await fixture.PrepareRejectionAsync(Report(aggregateClasses: PassingAggregateClasses,
            changedLine: ReportedLine.Missed));

        var result = await fixture.AcceptV3Async([]);

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
        Assert.Equal("NotEvaluated", result.PatchOutcome);
        Assert.Equal(CoveragePatchApplicabilityOutcome.Measured, result.PatchApplicability!.Composed.Line.Outcome);
        AssertV3Measured(result.PatchApplicability.Primary.Line, changedLines: 1, measurable: 1, covered: 0, percent: 0m);
        AssertV3Measured(result.PatchApplicability.Primary.Branch, changedLines: 1, measurable: 2, covered: 0, percent: 0m);
        AssertV3Measured(result.PatchApplicability.Composed.Line, changedLines: 1, measurable: 1, covered: 0, percent: 0m);
        AssertV3Measured(result.PatchApplicability.Composed.Branch, changedLines: 1, measurable: 2, covered: 0, percent: 0m);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("ASCOV307", diagnostic.Code);
        Assert.Equal("threshold-failed", diagnostic.Cause);
        Assert.True(result.Effects.GenerationCommitted);
        Assert.True(result.Effects.CleanupComplete);
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "rejection.json")));
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "acceptance.json")));
        using (var gate = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "composed-gate.json"))))
        {
            Assert.False(gate.RootElement.GetProperty("passed").GetBoolean());
            Assert.Equal(0, gate.RootElement.GetProperty("patchLine").GetProperty("covered").GetInt32());
            Assert.Equal(1, gate.RootElement.GetProperty("patchLine").GetProperty("measurable").GetInt32());
            Assert.Equal(0, gate.RootElement.GetProperty("patchLine").GetProperty("percent").GetDecimal());
        }

        var beforeVerify = Snapshot(fixture.Accepted);
        var verify = await CoverageFanIn.VerifyAsync(fixture.VerifyRequest([]));

        Assert.Equal(CoverageOperationOutcome.Rejected, verify.Outcome);
        Assert.False(verify.Verified);
        Assert.Contains(verify.Diagnostics, item => item.Code == "ASCOV302");
        Assert.False(verify.Effects.OutputCreated);
        Assert.False(verify.Effects.GenerationCommitted);
        Assert.Equal(beforeVerify, Snapshot(fixture.Accepted));
    }

    [Fact]
    public async Task V3DetectedPathCaseAliasPreservesForeignOutputAndPublishesOnlyToFreshOutput()
    {
        using var fixture = await Fixture.CreateAsync(sourcePatch);
        fixture.UseV3Contract();
        await fixture.PrepareRejectionAsync(Report(aggregateClasses: 1,
            changedLine: ReportedLine.BothBranchesHit, changedSourceFile: "src/example.cs"));

        var result = await fixture.AcceptV3Async([]);

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
        Assert.Equal("NotEvaluated", result.PatchOutcome);
        AssertV3Unverified(Assert.IsType<CoveragePatchApplicability>(result.PatchApplicability));
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("ASCOV302", diagnostic.Code);
        Assert.Equal("report-invalid", diagnostic.Cause);
        Assert.True(result.Effects.GenerationCommitted);
        Assert.True(result.Effects.CleanupComplete);
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Accepted, "generation.json")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Accepted, "patch-applicability.json")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Accepted, "rejection.json")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Accepted, "acceptance.json")));
        var primaryGatePath = TestPathUtils.PathUnder(fixture.Accepted, "primary-gate.json");
        var composedGatePath = TestPathUtils.PathUnder(fixture.Accepted, "composed-gate.json");
        Assert.True(File.Exists(primaryGatePath));
        Assert.True(File.Exists(composedGatePath));
        using (var rejection = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(fixture.Accepted, "rejection.json"))))
        {
            Assert.Equal(Hash(File.ReadAllBytes(primaryGatePath)), rejection.RootElement.GetProperty("primaryGateSha256").GetString());
            Assert.Equal(Hash(File.ReadAllBytes(composedGatePath)), rejection.RootElement.GetProperty("composedGateSha256").GetString());
        }
        using (var claim = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(fixture.Accepted, "patch-applicability.json"))))
            AssertUnverifiedClaim(claim.RootElement);

        var beforeVerify = Snapshot(fixture.Accepted);
        var verify = await CoverageFanIn.VerifyAsync(fixture.VerifyRequest([]));

        Assert.Equal(CoverageOperationOutcome.Rejected, verify.Outcome);
        Assert.False(verify.Verified);
        Assert.Contains(verify.Diagnostics, item => item.Code == "ASCOV302");
        Assert.Equal(beforeVerify, Snapshot(fixture.Accepted));

        // The same immutable captures must leave a caller-owned destination untouched.
        var destination = TestPathUtils.PathUnder(fixture.Temp.Path, "foreign");
        Directory.CreateDirectory(destination);
        var foreign = fixture.Temp.WriteFile(TestPathUtils.RelativePath("foreign", "foreign.txt"), "preserve caller-owned output\n");
        var before = Snapshot(destination);

        var refused = await fixture.AcceptV3Async([], outputDirectory: destination);

        Assert.Equal(CoverageOperationOutcome.Rejected, refused.Outcome);
        Assert.False(refused.Accepted);
        Assert.False(refused.Verified);
        AssertV3Unverified(Assert.IsType<CoveragePatchApplicability>(refused.PatchApplicability));
        Assert.False(refused.Effects.OutputCreated);
        Assert.False(refused.Effects.GenerationCommitted);
        Assert.Equal(before, Snapshot(destination));
        Assert.Equal("preserve caller-owned output\n", File.ReadAllText(foreign));
        Assert.False(File.Exists(TestPathUtils.PathUnder(destination, "generation.json")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(destination, "rejection.json")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(destination, "acceptance.json")));
        Assert.Equal(beforeVerify, Snapshot(fixture.Accepted));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public async Task V3ExcludedOrSilentlyOmittedChangedSourceMayBeNAAcrossZeroAndMixedPatches(
        bool hasOtherReportedAddition, int changedLines)
    {
        using var fixture = await Fixture.CreatePrivateAsync(baseline);
        await fixture.SelectExcludedPatchAsync(hasOtherReportedAddition);
        fixture.UseV3Contract();
        await fixture.CapturePrimaryAsync(Report(aggregateClasses: 1, aggregateAddedLine: hasOtherReportedAddition));
        await fixture.ComposeAsync([]);

        var result = await fixture.AcceptV3Async([]);

        AssertV3Accepted(result);
        Assert.Equal(3, fixture.Policy.ContractVersion);
        Assert.Equal(CoveragePolicyEncoding.InitialReportProfileId, fixture.Policy.ReportProfileId);
        var applicability = Assert.IsType<CoveragePatchApplicability>(result.PatchApplicability);
        if (!hasOtherReportedAddition)
        {
            AssertV3NotApplicable(applicability.Primary.Line, changedLines);
            AssertV3NotApplicable(applicability.Primary.Branch, changedLines);
            AssertV3NotApplicable(applicability.Composed.Line, changedLines);
            AssertV3NotApplicable(applicability.Composed.Branch, changedLines);
        }
        else
        {
            AssertV3Measured(applicability.Primary.Line, changedLines, measurable: 1, covered: 1, percent: 100m);
            AssertV3NotApplicable(applicability.Primary.Branch, changedLines);
            AssertV3Measured(applicability.Composed.Line, changedLines, measurable: 1, covered: 1, percent: 100m);
            AssertV3NotApplicable(applicability.Composed.Branch, changedLines);
        }
        AssertValidNonzeroPrimaryAggregate(fixture);
        await AssertV3ReadOnlyVerifyAsync(fixture, [], result);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ContractVersionPreservesItsAcceptanceToNumericRejectionRetentionPurpose(int contractVersion)
    {
        using var fixture = await Fixture.CreateAsync(sourcePatch);
        if (contractVersion == 3) fixture.UseV3Contract();
        await fixture.CapturePrimaryAsync(Report(aggregateClasses: 1, changedLine: ReportedLine.BothBranchesHit));
        await fixture.ComposeAsync([]);
        string? v2Diff = null;
        string? v3Hash = null;
        if (contractVersion == 2) v2Diff = await fixture.ReadDiffAsync();
        else v3Hash = await fixture.ReadPatchHashAsync();

        var accepted = contractVersion == 2
            ? await fixture.AcceptAsync([], v2Diff!)
            : await fixture.AcceptV3Async([], v3Hash!);
        Assert.Equal(CoverageOperationOutcome.Succeeded, accepted.Outcome);
        Assert.True(accepted.Accepted);
        var beforeReplacement = Snapshot(fixture.Accepted);

        await fixture.CapturePrimaryAsync(Report(aggregateClasses: PassingAggregateClasses,
            changedLine: ReportedLine.Missed), CoverageOutputMode.ReplaceOwned);
        await fixture.ComposeAsync([], CoverageOutputMode.ReplaceOwned);
        var rejected = contractVersion == 2
            ? await fixture.AcceptAsync([], v2Diff!, CoverageOutputMode.ReplaceOwned)
            : await fixture.AcceptV3Async([], v3Hash!, CoverageOutputMode.ReplaceOwned);

        Assert.Equal(CoverageOperationOutcome.Rejected, rejected.Outcome);
        Assert.False(rejected.Accepted);
        Assert.False(rejected.Verified);
        Assert.True(rejected.PatchApplicability is null == (contractVersion == 2));
        if (contractVersion == 2)
        {
            Assert.True(rejected.Effects.GenerationCommitted);
            Assert.True(File.Exists(Path.Join(fixture.Accepted, "rejection.json")));
            Assert.False(File.Exists(Path.Join(fixture.Accepted, "acceptance.json")));
            using var marker = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "generation.json")));
            Assert.Equal("rejected-gates", marker.RootElement.GetProperty("stage").GetString());
        }
        else
        {
            AssertV3Measured(rejected.PatchApplicability!.Composed.Line,
                changedLines: 1, measurable: 1, covered: 0, percent: 0m);
            Assert.False(rejected.Effects.GenerationCommitted);
            Assert.Equal(beforeReplacement, Snapshot(fixture.Accepted));
            Assert.True(File.Exists(Path.Join(fixture.Accepted, "acceptance.json")));
            Assert.False(File.Exists(Path.Join(fixture.Accepted, "rejection.json")));
        }
    }

    private static void AssertV3Accepted(CoverageFanInResult result)
    {
        Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
        Assert.True(result.Accepted);
        Assert.True(result.Verified);
        Assert.Equal("PatchAccepted", result.PatchOutcome);
        Assert.NotNull(result.PatchApplicability);
    }

    private static async Task AssertV3ReadOnlyVerifyAsync(Fixture fixture, IReadOnlyList<string> supplements, CoverageFanInResult accepted)
    {
        var beforeVerify = Snapshot(fixture.Accepted);
        var verified = await CoverageFanIn.VerifyAsync(fixture.VerifyRequest(supplements));
        Assert.Equal(CoverageOperationOutcome.Succeeded, verified.Outcome);
        Assert.True(verified.Verified);
        Assert.False(verified.Accepted);
        Assert.True(verified.PatchApplicability is not null);
        Assert.Equal(accepted.PatchApplicability, verified.PatchApplicability);
        Assert.False(verified.Effects.OutputCreated);
        Assert.False(verified.Effects.GenerationCommitted);
        Assert.Equal(beforeVerify, Snapshot(fixture.Accepted));
    }

    private static void AssertV3NotApplicable(CoveragePatchMetricResult metric, int changedLines)
    {
        Assert.Equal(CoveragePatchApplicabilityOutcome.NotApplicable, metric.Outcome);
        Assert.Equal("no-reported-patch-points", metric.Reason);
        Assert.Equal(changedLines, metric.ChangedLines);
        Assert.Equal(0, metric.Measurable);
        Assert.Equal(0, metric.Covered);
        Assert.Null(metric.Percent);
    }

    private static void AssertV3Measured(CoveragePatchMetricResult metric, int changedLines,
        int measurable, int covered, decimal percent)
    {
        Assert.Equal(CoveragePatchApplicabilityOutcome.Measured, metric.Outcome);
        Assert.Equal("reported-points", metric.Reason);
        Assert.Equal(changedLines, metric.ChangedLines);
        Assert.Equal(measurable, metric.Measurable);
        Assert.Equal(covered, metric.Covered);
        Assert.Equal(percent, metric.Percent);
    }

    private static void AssertV3Unverified(CoveragePatchApplicability applicability)
    {
        AssertV3Unverified(applicability.Primary.Line);
        AssertV3Unverified(applicability.Primary.Branch);
        AssertV3Unverified(applicability.Composed.Line);
        AssertV3Unverified(applicability.Composed.Branch);
    }

    private static void AssertV3Unverified(CoveragePatchMetricResult metric)
    {
        Assert.Equal(CoveragePatchApplicabilityOutcome.Unverified, metric.Outcome);
        Assert.Equal("invalid-evidence", metric.Reason);
        Assert.Null(metric.ChangedLines);
        Assert.Null(metric.Measurable);
        Assert.Null(metric.Covered);
        Assert.Null(metric.Percent);
    }

    private static void AssertUnverifiedClaim(JsonElement claim)
    {
        foreach (var stage in new[] { "primary", "composed" })
        {
            var metrics = claim.GetProperty(stage);
            foreach (var metric in new[] { metrics.GetProperty("line"), metrics.GetProperty("branch") })
            {
                Assert.Equal("unverified", metric.GetProperty("outcome").GetString());
                Assert.Equal("invalid-evidence", metric.GetProperty("reason").GetString());
                Assert.Equal(JsonValueKind.Null, metric.GetProperty("changedLines").ValueKind);
                Assert.Equal(JsonValueKind.Null, metric.GetProperty("measurable").ValueKind);
                Assert.Equal(JsonValueKind.Null, metric.GetProperty("covered").ValueKind);
                Assert.Equal(JsonValueKind.Null, metric.GetProperty("percent").ValueKind);
            }
        }
    }

    private static void AssertValidNonzeroPrimaryAggregate(Fixture fixture)
    {
        using var primaryGate = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "primary-gate.json")));
        var gate = primaryGate.RootElement;
        Assert.True(gate.GetProperty("passed").GetBoolean());
        Assert.True(gate.GetProperty("line").GetProperty("valid").GetInt32() > 0);
        Assert.True(gate.GetProperty("branch").GetProperty("valid").GetInt32() > 0);
    }

    private static void AssertV2PositivePrimaryLineRefusal(CoverageFanInResult result)
    {
        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
        Assert.Equal("NotEvaluated", result.PatchOutcome);
        Assert.False(result.Effects.OutputCreated);
        Assert.False(result.Effects.GenerationCommitted);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("ASCOV302", diagnostic.Code);
        Assert.Equal("accept", diagnostic.Stage);
        Assert.Equal("accept", diagnostic.Field);
        Assert.Empty(result.Artifacts);
    }

    private static void AssertV2EmptyPatchMetric(CoverageGateResult result, int changedLines)
    {
        Assert.True(result.Passed);
        Assert.NotNull(result.PatchLineCoverage);
        Assert.Equal(changedLines, result.PatchLineCoverage.ChangedLines);
        Assert.Equal(0, result.PatchLineCoverage.MeasurableLines);
        Assert.Equal(0, result.PatchLineCoverage.CoveredLines);
        Assert.Equal(100m, result.PatchLineCoverage.Percent);
        Assert.NotNull(result.PatchBranchCoverage);
        Assert.Equal(changedLines, result.PatchBranchCoverage.ChangedLines);
        Assert.Equal(0, result.PatchBranchCoverage.MeasurableBranches);
        Assert.Equal(0, result.PatchBranchCoverage.CoveredBranches);
        Assert.Equal(100m, result.PatchBranchCoverage.Percent);
        Assert.True(result.LineCoverage.Valid > 0);
        Assert.True(result.BranchCoverage.Valid > 0);
    }

    private static void AssertV2BranchlessMetrics(JsonElement gate)
    {
        var line = gate.GetProperty("patchLine");
        Assert.Equal(1, line.GetProperty("changed").GetInt32());
        Assert.Equal(1, line.GetProperty("measurable").GetInt32());
        Assert.Equal(1, line.GetProperty("covered").GetInt32());
        Assert.Equal(100m, line.GetProperty("percent").GetDecimal());

        var branch = gate.GetProperty("patchBranch");
        Assert.Equal(1, branch.GetProperty("changed").GetInt32());
        Assert.Equal(0, branch.GetProperty("measurable").GetInt32());
        Assert.Equal(0, branch.GetProperty("covered").GetInt32());
        Assert.Equal(100m, branch.GetProperty("percent").GetDecimal());
    }

    // Twenty covered lines keep the primary aggregate above 95% even with one missed line.
    private const int PassingAggregateClasses = 20;

    internal enum ReportedLine { Missed, BranchlessHit, OneBranchHit, BothBranchesHit }

    private static string Report(int aggregateClasses = 0, ReportedLine? changedLine = null,
        string changedSourceFile = "src/Example.cs", bool aggregateAddedLine = false)
    {
        var classes = new XElement("classes");
        var lineValid = 0;
        var lineCovered = 0;
        var branchValid = 0;
        var branchCovered = 0;
        void AddClass(string name, string file, ReportedLine observation, int lineNumber = 1)
        {
            var hit = observation != ReportedLine.Missed;
            var line = new XElement("line", new XAttribute("number", lineNumber), new XAttribute("hits", hit ? 1 : 0));
            lineValid++;
            if (hit) lineCovered++;
            if (observation != ReportedLine.BranchlessHit)
            {
                var covered = observation switch
                {
                    ReportedLine.Missed => 0,
                    ReportedLine.OneBranchHit => 1,
                    ReportedLine.BothBranchesHit => 2,
                    _ => throw new ArgumentOutOfRangeException(nameof(observation))
                };
                line.Add(new XAttribute("branch", "true"));
                line.Add(new XAttribute("condition-coverage", $"{covered * 50}% ({covered}/2)"));
                branchValid += 2;
                branchCovered += covered;
            }
            classes.Add(new XElement("class", new XAttribute("name", name), new XAttribute("filename", file),
                new XElement("lines", line)));
        }

        for (var index = 0; index < aggregateClasses; index++)
            AddClass(index == 0 ? "Aggregate" : $"Aggregate{index}", "src/Aggregate.cs", ReportedLine.BothBranchesHit);
        if (aggregateAddedLine) AddClass("AggregateAdded", "src/Aggregate.cs", ReportedLine.BranchlessHit, lineNumber: 2);
        if (changedLine is { } observation) AddClass("Example", changedSourceFile, observation);

        var document = new XDocument(new XElement("coverage",
            new XAttribute("lines-covered", lineCovered),
            new XAttribute("lines-valid", lineValid),
            new XAttribute("branches-covered", branchCovered),
            new XAttribute("branches-valid", branchValid),
            new XAttribute("line-rate", Rate(lineCovered, lineValid)),
            new XAttribute("branch-rate", Rate(branchCovered, branchValid)),
            new XElement("packages", new XElement("package", new XAttribute("name", "fixture"), classes))));
        return document.ToString(SaveOptions.DisableFormatting);
    }

    private static string Rate(int covered, int valid) => valid == 0 ? "0"
        : (covered / (decimal)valid).ToString("0.################", CultureInfo.InvariantCulture);

    private static IEnumerable<string> AddedLines(string diff) => diff.Split('\n')
        .Where(line => line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal));

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string[] Snapshot(string directory) => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(directory, path) + ":" + Hash(File.ReadAllBytes(path)))
        .Order(StringComparer.Ordinal).ToArray();

    private static (string Path, string Content)[] BaselineFiles =>
    [
        ("checks/Verification.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"),
        ("src/Aggregate.cs", "public sealed class Aggregate { }\n"),
        ("src/Example.cs", "public sealed class Example { }\n"),
        ("coverage.manifest", "version=1\n")
    ];

    /// <summary>One committed two-revision history for cases that only read the same source change.</summary>
    public sealed class SourcePatch() : CoverageFanInTestRepository(
        BaselineFiles, ("src/Example.cs", "public sealed class Example { public int Value => 1; }\n"))
    {
        private Task<string>? _patchHash;

        /// <summary>Setup-only identity queries for the immutable source edit.</summary>
        internal CoverageFanInFixtureQueries RejectionQueries { get; } = new();

        /// <summary>Computes the expected hash once for the fixed source edit in this history.</summary>
        /// <remarks>Callers with another base or checkout must read their own patch.</remarks>
        internal async Task<string> ReadPatchHashAsync(CoverageFanInPolicy policy)
        {
            Assert.Equal(await IdentityAsync(), policy.Source);
            Assert.Equal(BaseCommit, policy.Gate.DiffBase);
            return await (_patchHash ??= CoverageFanInFixtureSource.ReadPatchHashAsync(
                Repository, Assert.IsType<string>(BaseCommit), policy.Source.Commit));
        }
    }

    /// <summary>Identifies an immutable history used by more than one policy or comparison.</summary>
    internal enum Patch { Manifest, Worker, Replay }

    /// <summary>Builds each immutable SHA-1 history once. Only setup may edit these checkouts.</summary>
    public sealed class Sha1Baseline() : CoverageFanInTestRepository(
        [.. BaselineFiles, ("src/Retired.cs", "public sealed class Retired { }\n")], objectFormat: "sha1")
    {
        private readonly Dictionary<Patch, Fixture> _histories = new();

        /// <summary>Returns a committed history with a new policy, artifact home and producer tree per case.</summary>
        internal async Task<Fixture> OpenAsync(Patch patch)
        {
            var history = await GetHistoryAsync(patch);
            return await Fixture.FromHistoryAsync(history, copyWorker: false);
        }

        private async Task<Fixture> GetHistoryAsync(Patch patch)
        {
            if (_histories.TryGetValue(patch, out var ready)) return ready;

            // A replay commit must never advance the checkout used by the worker-only cases.
            var history = patch == Patch.Replay
                ? await Fixture.FromHistoryAsync(await GetHistoryAsync(Patch.Worker), copyWorker: true)
                : await Fixture.CreatePrivateAsync(this);
            await CoverageFanInFixture.PrepareAsync(history, async row =>
            {
                switch (patch)
                {
                    case Patch.Manifest: await row.SelectManifestOnlyPatchAsync(); break;
                    case Patch.Worker: await row.CommitWorkerAsync(); break;
                    case Patch.Replay: await row.CommitReplayFixtureAsync(); break;
                    default: throw new ArgumentOutOfRangeException(nameof(patch));
                }
                row.ReleaseArtifactHome();
            });
            _histories.Add(patch, history);
            return history;
        }

        /// <inheritdoc />
        public override void Dispose()
        {
            foreach (var history in _histories.Values) history.Dispose();
            base.Dispose();
        }
    }

    /// <summary>Independent history for the long object IDs in the explicit SHA-256 case.</summary>
    public sealed class Sha256Baseline() : CoverageFanInTestRepository(BaselineFiles, objectFormat: "sha256");

    /// <summary>Owns the producer files and store for one case, optionally using a read-only checkout.</summary>
    internal sealed class Fixture(string? repository = null) : CoverageFanInFixture(repository)
    {
        private SourcePatch? _sourcePatch;
        private CoverageFanInFixtureQueries _rejectionQueries = new();

        internal string PrimaryReport => Path.Join(Temp.Path, "producer", "primary.xml");
        internal string NativeReport => Path.Join(Temp.Path, "producer", "native.xml");
        internal string Timings => Path.Join(Temp.Path, "producer", "timings.json");
        internal string PrimaryCapture => Path.Join(Temp.Path, "primary-capture");
        internal string NativeCapture => Path.Join(Temp.Path, "native-capture");
        internal string Composed => Path.Join(Temp.Path, "composed");
        internal string Accepted => Path.Join(Temp.Path, "accepted");
        internal CoverageFanInPolicy Policy { get; private set; } = null!;
        internal string BaseCommit { get; private set; } = null!;
        internal string? WorkerCommit { get; private set; }

        /// <summary>Starts a new run against a committed fixture with a private artifact home.</summary>
        /// <param name="history">The prepared source checkout, with no live store registration.</param>
        /// <param name="copyWorker">Fork the worker checkout before committing a replay fixture.</param>
        internal static Task<Fixture> FromHistoryAsync(Fixture history, bool copyWorker) =>
            PrepareAsync(new Fixture(copyWorker ? null : history.Repository), row =>
            {
                if (copyWorker) TestGitCommandRunner.CopyFixtureRepository(history.Repository, row.Repository);
                else row._rejectionQueries = history._rejectionQueries;
                row.InitializePolicy(history.Policy.Source, history.BaseCommit);
                row.WorkerCommit = copyWorker ? history.Policy.Source.Commit : history.WorkerCommit;
                return Task.CompletedTask;
            });

        /// <summary>Shares immutable Git inputs. Each case owns its policy, store, reports and outputs.</summary>
        internal static Task<Fixture> CreateAsync(SourcePatch source) =>
            PrepareAsync(new Fixture(source.Repository), async fixture =>
            {
                var identity = await source.IdentityAsync();
                fixture._sourcePatch = source;
                fixture._rejectionQueries = source.RejectionQueries;
                fixture.InitializePolicy(identity, Assert.IsType<string>(source.BaseCommit));
            });

        /// <summary>Uses the unmodified initial commit with private outputs for a read-only comparison.</summary>
        /// <remarks>Use <see cref="CreatePrivateAsync"/> before editing files or advancing HEAD.</remarks>
        internal static Task<Fixture> OpenBaselineAsync(Sha1Baseline baseline) =>
            PrepareAsync(new Fixture(baseline.Repository), async fixture =>
            {
                fixture.InitializePolicy(await baseline.IdentityAsync());
                Assert.Null(baseline.BaseCommit);
            });

        /// <summary>
        /// Copies a committed baseline, including its index and objects. Only this copy may be edited.
        /// Each patch commit gets a fresh source identity before capture.
        /// </summary>
        internal static Task<Fixture> CreatePrivateAsync(CoverageFanInTestRepository template) =>
            PrepareAsync(new Fixture(), async fixture =>
            {
                var identity = await template.IdentityAsync();
                Assert.Null(template.BaseCommit);
                TestGitCommandRunner.CopyFixtureRepository(template.Repository, fixture.Repository);
                fixture.InitializePolicy(identity);
            });

        private void InitializePolicy(CoverageSourceIdentity identity, string? parent = null)
        {
            BaseCommit = parent ?? identity.Commit;
            Policy = new(identity,
                new("local", "workflow-tests", Guid.NewGuid().ToString("N"), 1),
                ["checks/Verification.csproj"], [], parent is null
                    ? new(CoverageGateMode.AggregateOnly)
                    : new(CoverageGateMode.AggregateAndPatch, DiffBase: "HEAD^"));
        }

        /// <summary>Fixes the combined XML allowance before capturing any evidence for this case.</summary>
        internal void SetRecordLimit(int limit) =>
            Policy = Policy with { Limits = new CoverageOperationLimits(TotalRecords: limit) };

        internal void UseV3Contract(string? diffBase = null) =>
            Policy = Policy with
            {
                ContractVersion = 3,
                ReportProfileId = CoveragePolicyEncoding.InitialReportProfileId,
                Gate = new(CoverageGateMode.AggregateAndPatch, DiffBase: diffBase ?? BaseCommit)
            };

        internal void UsePatchLineMode(string mode, decimal? minPatchBranch = null) =>
            Policy = Policy with
            {
                Gate = Policy.Gate with
                {
                    PatchLineMode = mode,
                    MinPatchBranch = minPatchBranch ?? Policy.Gate.MinPatchBranch
                }
            };

        internal void UseV3AggregateOnlyContract() =>
            Policy = Policy with
            {
                ContractVersion = 3,
                ReportProfileId = CoveragePolicyEncoding.InitialReportProfileId,
                Gate = new(CoverageGateMode.AggregateOnly, MinLine: 95, MinBranch: 85)
            };

        internal async Task SelectManifestOnlyPatchAsync()
        {
            File.WriteAllText(Path.Join(Repository, "coverage.manifest"), "version=1\nenabled=true\n");
            await CommitPatchAsync();
        }

        private const string WorkerPath = "Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/realm-ready/WorkerCommands.cs";

        internal async Task CommitWorkerAsync()
        {
            var worker = TestPathUtils.PathUnder(Repository, WorkerPath);
            Directory.CreateDirectory(Path.GetDirectoryName(worker)!);
            File.WriteAllText(worker, "class Example { public int Run(bool ready) => ready ? 0 : 1; }\n");
            await GitAsync("add", "--", worker);
            await CommitPatchAsync();
        }

        internal async Task CommitReplayFixtureAsync()
        {
            var replay = TestPathUtils.PathUnder(Repository, "tests", "keycloak-identity-feasibility", "replay.py");
            Directory.CreateDirectory(Path.GetDirectoryName(replay)!);
            File.WriteAllText(replay, "assert run_worker() == 0\n");
            await GitAsync("add", "--", replay);
            await CommitPatchAsync();
        }

        /// <summary>Builds the mixed worker measurements, using public capture and composition for passing cases.</summary>
        internal Task ComposeWorkerAsync(ReportedLine nativeLine, bool prepareRejection = false)
        {
            var primary = Report(aggregateClasses: PassingAggregateClasses,
                changedLine: ReportedLine.OneBranchHit, changedSourceFile: WorkerPath);
            var native = Report(changedLine: nativeLine, changedSourceFile: WorkerPath);
            return prepareRejection ? PrepareRejectionAsync(primary, native) : ComposeWithSyntheticNativeAsync(primary, native);
        }

        internal async Task ComposeWithSyntheticNativeAsync(string primaryReport, string nativeReport)
        {
            await CaptureWithSyntheticNativeAsync(primaryReport, nativeReport);
            await ComposeAsync([NativeCapture]);
        }

        /// <summary>Captures both reports without assuming composition will succeed, so tests can assert rejection.</summary>
        internal async Task CaptureWithSyntheticNativeAsync(string primaryReport, string nativeReport)
        {
            var supplement = SelectSyntheticSupplement();
            await CapturePrimaryAsync(primaryReport);
            await CaptureSupplementAsync(supplement, nativeReport);
        }

        private CoverageSupplement SelectSyntheticSupplement()
        {
            // Synthetic reports exercise composition on this fixture's HEAD without claiming native execution.
            var supplement = new CoverageSupplement("native-synthetic", CurrentPlatform, "Category=applicability");
            Policy = Policy with { Supplements = [supplement] };
            return supplement;
        }

        internal async Task SelectExcludedPatchAsync(bool addReportedPoint)
        {
            File.WriteAllText(Path.Join(Repository, "src/Example.cs"),
                "[System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]\npublic sealed class Example { public int Value => 1; }\n");
            if (addReportedPoint)
                File.WriteAllText(Path.Join(Repository, "src/Aggregate.cs"),
                    "public sealed class Aggregate { }\npublic sealed class AggregateAdded { }\n");
            await CommitPatchAsync();
        }

        /// <summary>Creates three independently identifiable changes with no surviving added lines.</summary>
        internal async Task SelectNoAddedLinesPatchAsync()
        {
            Directory.CreateDirectory(TestPathUtils.PathUnder(Repository, "docs"));
            File.Delete(TestPathUtils.PathUnder(Repository, "src", "Retired.cs"));
            File.Move(TestPathUtils.PathUnder(Repository, "src", "Example.cs"),
                TestPathUtils.PathUnder(Repository, "docs", "Example.cs"));
            File.WriteAllBytes(TestPathUtils.PathUnder(Repository, "docs", "Empty.cs"), []);
            await GitAsync("add", "--", "docs/Example.cs", "docs/Empty.cs");
            await CommitPatchAsync();
        }

        private async Task CommitPatchAsync()
        {
            // Tracked changes need no separate add. Callers stage new paths with git add or git mv.
            await EvidenceGitTestRunner.RunIdentityFixtureAsync(Repository, "commit", "--all", "-m", "applicability fixture patch");
            var identity = await CoverageFanInFixtureSource.ReadAsync(Repository);
            Policy = Policy with
            {
                Source = identity,
                Gate = new(CoverageGateMode.AggregateAndPatch, DiffBase: "HEAD^")
            };
        }

        /// <summary>Reads both Git views only for cases that also assert the parser's output.</summary>
        internal async Task<CoverageFanInDiffInput> ReadV3DiffAsync()
        {
            var expected = CoveragePolicyEncoding.CreateExpected(Policy);
            var budget = new CoverageFanInBudget(expected.Bounds.TotalBytes);
            var context = new CoverageFanInDiffContext(new(expected, Repository), budget);
            await context.InitializeAsync(CancellationToken.None);
            return await context.ReadAsync(CancellationToken.None);
        }

        /// <summary>Independently pins a linear patch. Private histories and nondefault comparisons use fresh Git.</summary>
        internal Task<string> ReadPatchHashAsync() =>
            _sourcePatch is not null && Policy is { ContractVersion: 3, DiffPolicyId: null, Limits: null }
                && Policy.Gate.DiffBase == BaseCommit
                ? _sourcePatch.ReadPatchHashAsync(Policy)
                : CoverageFanInFixtureSource.ReadPatchHashAsync(Repository, Policy.Gate.DiffBase!, Policy.Source.Commit);

        /// <summary>Runs public acceptance against a caller-pinned hash or the independently read fixture patch.</summary>
        internal async Task<CoverageFanInResult> AcceptV3Async(IReadOnlyList<string> supplements, string? patchHash = null,
            CoverageOutputMode outputMode = CoverageOutputMode.Fresh, string? outputDirectory = null) =>
            await CoverageFanIn.AcceptAsync(new(Policy, Repository, PrimaryCapture, supplements,
                Composed, outputDirectory ?? Accepted, outputMode)
            { ExpectedPatchSha256 = patchHash ?? await ReadPatchHashAsync() });

        internal async Task<CoverageFanInResult> AcceptAggregateOnlyV3Async() =>
            await CoverageFanIn.AcceptAsync(new(Policy, Repository, PrimaryCapture, [], Composed, Accepted));

        /// <summary>Rebinds a changed projection to a valid composition receipt to exercise the independent fact check.</summary>
        internal async Task ReplacePrimaryProjectionAsync(string report)
        {
            var files = ReadPayloads(Composed);
            files["primary-paths.cobertura.xml"] = Encoding.UTF8.GetBytes(report);
            var receipt = ReadObject(files["verification.json"]);
            receipt["primarySha256"] = Hash(files["primary-paths.cobertura.xml"]);
            files["verification.json"] = Canonical(receipt);
            await PublishGenerationAsync(Policy, Composed, "composition", files, replace: true);
        }

        internal async Task ForgeComposedLineAsNotApplicableAndRepublishAsync()
        {
            var files = ReadPayloads(Accepted);
            var applicability = ReadObject(files["patch-applicability.json"]);
            var composedClaim = (JsonObject)applicability["composed"]!;
            composedClaim["line"] = NotApplicableMetric(changedLines: 1);
            files["patch-applicability.json"] = Canonical(applicability);

            var composedGate = ReadObject(files["composed-gate.json"]);
            composedGate["patchLine"] = NotApplicableMetric(changedLines: 1);
            files["composed-gate.json"] = Canonical(composedGate);

            var receipt = ReadObject(files["acceptance.json"]);
            receipt["composedGateSha256"] = Hash(files["composed-gate.json"]);
            receipt["applicabilitySha256"] = Hash(files["patch-applicability.json"]);
            files["acceptance.json"] = Canonical(receipt);
            await PublishGenerationAsync(Policy, Accepted, "acceptance", files, replace: true);
        }

        private static JsonObject ReadObject(byte[] bytes) => JsonNode.Parse(bytes)!.AsObject();

        private static JsonObject NotApplicableMetric(int changedLines) => new()
        {
            ["outcome"] = "notApplicable",
            ["reason"] = "no-reported-patch-points",
            ["changedLines"] = changedLines,
            ["measurable"] = 0,
            ["covered"] = 0,
            ["percent"] = null
        };

        private static byte[] Canonical(JsonNode value)
        {
            using var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(value));
            return CoverageFanInV3Encoding.Canonical(document.RootElement);
        }

        /// <summary>Creates the primary report and timing inventory before capture in the case's private producer tree.</summary>
        private void WritePrimaryInputs(string report)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PrimaryReport)!);
            File.WriteAllText(PrimaryReport, report);
            File.WriteAllText(Timings, JsonSerializer.Serialize(new
            {
                configuration = Policy.Source.Configuration,
                coverageDriver = "collector",
                merge = new { exitCode = 0 },
                artifacts = new { coverageFiles = 1 },
                projects = new[]
                {
                    new
                    {
                        project = "checks/Verification.csproj",
                        exitCode = 0,
                        executionStatus = "completed",
                        coverageArtifactStatus = "produced"
                    }
                }
            }));
        }

        /// <summary>Prepares a v3 primary and composition for a paired acceptance and rejection theory.</summary>
        /// <param name="report">This case's complete producer report.</param>
        /// <param name="expectRejection">Reuse only setup queries on a fixed checkout for the rejection case.
        /// The successful case exercises the public capture and composition with live commands.</param>
        internal async Task PreparePrimaryAsync(string report, bool expectRejection)
        {
            if (expectRejection)
            {
                await PrepareRejectionAsync(report);
                return;
            }

            await CapturePrimaryAsync(report);
            await ComposeAsync([]);
        }

        /// <summary>Prepares a fixed checkout for a public acceptance that should reject its evidence.</summary>
        internal async Task PrepareRejectionAsync(string report, string? nativeReport = null)
        {
            WritePrimaryInputs(report);
            var supplement = nativeReport is null ? null : SelectSyntheticSupplement();
            var expected = CoveragePolicyEncoding.CreateExpected(Policy);
            if (nativeReport is not null) File.WriteAllText(NativeReport, nativeReport);
            CoverageFanInEngineRequest? native = supplement is null ? null : new(expected, Repository,
                NativeCapture, supplement.Id, CoveragePath: NativeReport, RawCoveragePath: NativeReport);
            await _rejectionQueries.PrepareRejectionAsync(new(expected, Repository,
                PrimaryCapture, CoveragePath: PrimaryReport, TimingsPath: Timings), Composed, native);
        }

        internal async Task CapturePrimaryAsync(string report, CoverageOutputMode outputMode = CoverageOutputMode.Fresh)
        {
            WritePrimaryInputs(report);
            var result = await CoverageFanIn.CaptureAsync(new(Policy, Repository, PrimaryCapture,
                "primary", PrimaryReport, Timings, OutputMode: outputMode));
            Assert.True(result.Outcome == CoverageOperationOutcome.Succeeded, JsonSerializer.Serialize(result));
        }

        private async Task CaptureSupplementAsync(CoverageSupplement supplement, string report)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(NativeReport)!);
            File.WriteAllText(NativeReport, report);
            var result = await CoverageFanIn.CaptureAsync(new(Policy, Repository, NativeCapture,
                supplement.Id, CoveragePath: NativeReport, RawCoveragePath: NativeReport));
            Assert.True(result.Outcome == CoverageOperationOutcome.Succeeded, JsonSerializer.Serialize(result));
            Assert.Equal(CoverageObservation.TrustedProducer, result.Observation);
        }

        internal async Task ComposeAsync(IReadOnlyList<string> supplements, CoverageOutputMode outputMode = CoverageOutputMode.Fresh)
        {
            var result = await CoverageFanIn.ComposeAsync(new(Policy, Repository, PrimaryCapture,
                supplements, Composed, outputMode));
            Assert.True(result.Outcome == CoverageOperationOutcome.Succeeded, JsonSerializer.Serialize(result));
        }

        internal async Task<string> ReadDiffAsync() =>
            await GitDiffReader.ReadDiffAsync(Repository, Policy.Gate.DiffBase!, CancellationToken.None);

        internal async Task<CoverageGateResult> EvaluatePatchAsync(string coveragePath, string diff)
        {
            var patch = new CoveragePatchRequest(Repository, Policy.Gate.DiffBase!, 95m,
                _ => Task.FromResult(diff), 85m, PatchLineMode.Codecov);
            return await CoverageGateEvaluator.EvaluateAsync(new CoverageGateRequest(coveragePath,
                Path.Join(Temp.Path, "gate-evaluation"), 95m, 85m, patch, 0.5m), CancellationToken.None);
        }

        internal async Task<CoverageFanInResult> AcceptAsync(IReadOnlyList<string> supplements, string diff,
            CoverageOutputMode outputMode = CoverageOutputMode.Fresh)
        {
            var expectedPatchHash = Hash(Encoding.UTF8.GetBytes(diff));
            return await CoverageFanIn.AcceptAsync(new(Policy, Repository, PrimaryCapture, supplements,
                Composed, Accepted, outputMode)
            { ExpectedPatchSha256 = expectedPatchHash });
        }

        internal CoverageVerifyRequest VerifyRequest(IReadOnlyList<string> supplements) =>
            new(Policy, Repository, PrimaryCapture, supplements, Composed, Accepted);
    }
}
