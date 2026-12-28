using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using SystemConsole = System.Console;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class LocalEvidenceReuseDiagnosticsTests
{
    [Fact]
    public void AnnounceReuseMiss_RejectsAReusedPass()
    {
        var inputs = new LocalEvidenceInputFingerprint.Snapshot("verified-inputs", PackageProjectSnapshot.NotSelected,
            LocalEvidenceInputFingerprint.UnavailableReason.None);

        Assert.Throws<ArgumentOutOfRangeException>("decision", () =>
            RepositoryEvidenceOutputMessages.AnnounceReuseMiss(LocalEvidenceReuse.Decision.Reused, inputs));
    }

    [Theory]
    [InlineData((int)LocalEvidenceReuse.Decision.SdkUnavailable, (int)LocalEvidenceInputFingerprint.UnavailableReason.SdkUnavailable, null,
        "the selected .NET SDK could not be fingerprinted.")]
    [InlineData((int)LocalEvidenceReuse.Decision.InputsUnavailable, (int)LocalEvidenceInputFingerprint.UnavailableReason.InputsUnavailable,
        ".gstack/link", "validation inputs could not be fingerprinted. Could not read worktree input '.gstack/link'.")]
    [InlineData((int)LocalEvidenceReuse.Decision.InputsUnavailable,
        (int)LocalEvidenceInputFingerprint.UnavailableReason.NuGetConfigurationUnavailable, null,
        "the effective NuGet configuration could not be fingerprinted.")]
    public async Task ExplainWhyEvidenceWillRunFresh(int decision, int reason, string? path, string message)
    {
        var snapshot = new LocalEvidenceInputFingerprint.Snapshot(null, PackageProjectSnapshot.NotSelected,
            (LocalEvidenceInputFingerprint.UnavailableReason)reason, path);
        var output = await CaptureConsoleAsync(() =>
        {
            RepositoryEvidenceOutputMessages.AnnounceReuseMiss((LocalEvidenceReuse.Decision)decision, snapshot);
            return Task.FromResult(0);
        });

        Assert.Equal($"Local evidence reuse skipped: {message}{Environment.NewLine}", output.StandardOutput);
    }

    [Theory]
    [InlineData("local", "invalid")]
    [InlineData("local-plan", "false")]
    public async Task Program_RunAsync_RejectsUnsupportedFreshOptions(string operation, string fresh)
    {
        var output = TestPathUtils.PathUnder(Path.GetTempPath(), "appsurface-invalid-option-" + Guid.NewGuid().ToString("N"));
        using var console = new FakeInMemoryConsole();
        var exitCode = await Program.RunAsync(
            [operation, "--fresh", fresh, "--output", output], console: console);

        Assert.Equal(2, exitCode);
        Assert.Contains("--fresh", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task LocalEvidenceWorkflow_RunAsync_RejectsFreshPlanningAtInternalSeam()
    {
        var output = TestPathUtils.PathUnder(Path.GetTempPath(), "appsurface-invalid-option-" + Guid.NewGuid().ToString("N"));
        var request = new LocalEvidenceRequest(PlanOnly: true) { Fresh = true, Output = output };

        var failure = await Assert.ThrowsAsync<ValidationUsageException>(() =>
            new LocalEvidenceWorkflow().RunAsync(request, CancellationToken.None));

        Assert.Contains("--fresh is only supported by local.", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task RequiredPackageInventoryFailure_DeclinesReuseAndReportsFreshRunReason()
    {
        var temporaryRoot = Directory.CreateTempSubdirectory("local-evidence-reuse-diagnostics-");
        try
        {
            var repository = TestPathUtils.PathUnder(temporaryRoot.FullName, "missing-repository");
            var profile = new EvidenceProfile("packages", EvidenceProfileScope.Targeted, [],
                [EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.PackageChecksId)], []);
            var inputs = new LocalEvidenceInputFingerprint.Inputs(repository, "origin/main", "comparison",
                "plan", "policy", "all", null, profile);
            var controlDirectory = TestPathUtils.PathUnder(temporaryRoot.FullName, ".git", "appsurface-local-evidence");
            Directory.CreateDirectory(controlDirectory);
            var receiptPath = TestPathUtils.PathUnder(controlDirectory, "latest-pass.json");
            await File.WriteAllTextAsync(receiptPath, "{}");

            var sourceVerificationCalls = 0;
            var reuse = new LocalEvidenceReuse(controlDirectory, TestPathUtils.PathUnder(controlDirectory, "latest.zip"));
            var settlement = new RepositoryCommandSettlement();
            var result = await reuse.LookupAsync(token => LocalEvidenceInputFingerprint.CaptureAsync(inputs, settlement, token),
                forceFresh: false, VerifySourceAsync, CancellationToken.None);

            Task VerifySourceAsync(CancellationToken _)
            {
                sourceVerificationCalls++;
                return Task.CompletedTask;
            }

            Assert.Equal(LocalEvidenceReuse.Decision.InputsUnavailable, result.Decision);
            Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.InputsUnavailable, result.Inputs.Reason);
            Assert.Null(result.Inputs.Digest);
            Assert.True(result.Inputs.PackageProjects.IsRequired);
            Assert.False(result.Inputs.PackageProjects.IsCaptured);
            Assert.Equal(0, sourceVerificationCalls);
            Assert.Equal("{}", await File.ReadAllTextAsync(receiptPath));

            var output = await CaptureConsoleAsync(() =>
            {
                RepositoryEvidenceOutputMessages.AnnounceReuseMiss(result.Decision, result.Inputs);
                return Task.FromResult(0);
            });

            Assert.Equal("Local evidence reuse skipped: validation inputs could not be fingerprinted." + Environment.NewLine,
                output.StandardOutput);
            var verificationFailure = Assert.Throws<PackageProjectSnapshot.VerificationException>(() =>
                result.Inputs.PackageProjects.Verify(PackageProjectSnapshot.NotSelected));
            Assert.Contains("local package project inputs could not be captured before evidence", verificationFailure.Diagnostic,
                StringComparison.Ordinal);

            var inventoryRoot = TestPathUtils.PathUnder(temporaryRoot.FullName, "inventory-root");
            Directory.CreateDirectory(inventoryRoot);
            var capturedProjects = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(
                inventoryRoot, CancellationToken.None, new HashSet<string>(StringComparer.Ordinal));
            Assert.True(capturedProjects.IsCaptured);
            var finalizationFailure = Assert.Throws<PackageProjectSnapshot.VerificationException>(() =>
                capturedProjects.Verify(PackageProjectSnapshot.NotSelected));
            Assert.Contains("local package project inputs changed or could not be verified during evidence",
                finalizationFailure.Diagnostic, StringComparison.Ordinal);
        }
        finally
        {
            temporaryRoot.Delete(recursive: true);
        }
    }

    private static async Task<CapturedConsole> CaptureConsoleAsync(Func<Task<int>> action)
    {
        var originalOutput = SystemConsole.Out;
        var originalError = SystemConsole.Error;
        using var standardOutput = new StringWriter();
        using var standardError = new StringWriter();

        try
        {
            SystemConsole.SetOut(standardOutput);
            SystemConsole.SetError(standardError);
            var exitCode = await action();
            return new(exitCode, standardOutput.ToString(), standardError.ToString());
        }
        finally
        {
            SystemConsole.SetOut(originalOutput);
            SystemConsole.SetError(originalError);
        }
    }

    private sealed record CapturedConsole(int ExitCode, string StandardOutput, string StandardError);
}
