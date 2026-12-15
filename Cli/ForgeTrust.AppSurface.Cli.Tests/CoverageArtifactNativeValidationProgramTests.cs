using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

// The native collector retains the workflow's raw MoveNext records separately from
// the folded primary report. Exercise the actual receipt/exit boundary in that cohort.
[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-state")]
public sealed class CoverageArtifactNativeValidationProgramTests
{
    [Theory]
    [InlineData("Native package journeys selected:", "cancelled", true, 130)]
    [InlineData("Recipe:", "failed", false, 1)]
    public async Task CancellationAfterPlanOrReceiptFinalization_UsesReceiptOutcomeForExitCode(
        string cancellationLine,
        string expectedOutcome,
        bool expectedCallerCancellation,
        int expectedExitCode)
    {
        using var directory = TestDirectory.Create();
        var package = TestPathUtils.PathUnder(directory.Path, "candidate.nupkg");
        await File.WriteAllBytesAsync(package, []);
        var output = TestPathUtils.PathUnder(directory.Path, "evidence");
        using var cancellation = new CancellationTokenSource();
        using var writer = new CancelOnLineWriter(cancellation, cancellationLine);

        var exitCode = await PackageRecipeWorkflow.RunAsync(
            new PackageRecipeWorkflow.Request(package, "1.0.0", new string('a', 40), TestDotnetHost.Resolve(), output)
            {
                Mode = "storage",
                ScratchParent = directory.Path,
                MaximumScratchBytes = 1048576,
                MinimumFreeBytes = 0,
            }, writer, cancellation.Token);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Contains("Recipe: " + expectedOutcome, writer.ToString(), StringComparison.Ordinal);
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "evidence-plan.json")));
        var receipt = NativeValidationReceiptCodec.Deserialize(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "native-validation-receipt.json")));
        Assert.True(NativeValidationReceiptCodec.Verify(plan, receipt));
        Assert.Equal(expectedOutcome, receipt.RunOutcome);
        Assert.Equal(expectedCallerCancellation, receipt.CallerCancellationRequested);
        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal("none", receipt.EvidenceHostClaim);
        Assert.Equal("none", receipt.EvidenceHostEligibility);
        Assert.False(receipt.EvidenceHostProofProduced);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output, "evidence-manifest.json")));
    }

    private sealed class CancelOnLineWriter(CancellationTokenSource cancellation, string linePrefix) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value?.StartsWith(linePrefix, StringComparison.Ordinal) == true) cancellation.Cancel();
        }
    }

}
