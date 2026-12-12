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
        var result = await CaptureConsoleAsync(() => Program.RunAsync(
            ["--operation", operation, "--fresh", fresh, "--output", output], CancellationToken.None));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Validation failed: ArgumentException.", result.StandardError, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData("local", "invalid")]
    [InlineData("local-plan", "false")]
    public async Task LocalEvidenceWorkflow_RunAsync_RejectsUnsupportedFreshOptionsAtInternalSeam(
        string operation, string fresh)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["--operation"] = operation,
            ["--fresh"] = fresh,
        };

        var failure = await Assert.ThrowsAsync<ArgumentException>(() =>
            new LocalEvidenceWorkflow().RunAsync(options, CancellationToken.None));

        Assert.Contains("--fresh requires true or false and is only supported by local.", failure.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequiredPackageInventoryFailure_DeclinesReuseAndReportsFreshRunReason()
    {
        var temporaryRoot = Directory.CreateTempSubdirectory("local-evidence-reuse-diagnostics-");
        try
        {
            var repository = TestPathUtils.PathUnder(temporaryRoot.FullName, "missing-repository");
            var inputs = new LocalEvidenceInputFingerprint.Inputs(repository, "origin/main", "comparison",
                "plan", "policy", "all", null, IncludesPackageChecks: true);
            var controlDirectory = TestPathUtils.PathUnder(temporaryRoot.FullName, ".git", "appsurface-local-evidence");
            Directory.CreateDirectory(controlDirectory);
            var receiptPath = TestPathUtils.PathUnder(controlDirectory, "latest-pass.json");
            await File.WriteAllTextAsync(receiptPath, "{}");

            var sourceVerificationCalls = 0;
            var reuse = new LocalEvidenceReuse(controlDirectory, TestPathUtils.PathUnder(controlDirectory, "latest.zip"));
            var result = await reuse.BeginAsync(inputs, forceFresh: false, new RepositoryCommandSettlement(), _ =>
            {
                sourceVerificationCalls++;
                return Task.CompletedTask;
            }, CancellationToken.None);

            Assert.Equal(LocalEvidenceReuse.Decision.InputsUnavailable, result.Decision);
            Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.InputsUnavailable, result.Inputs.Reason);
            Assert.Null(result.Inputs.Digest);
            Assert.True(result.Inputs.PackageProjects.IsRequired);
            Assert.False(result.Inputs.PackageProjects.IsCaptured);
            Assert.Equal(0, sourceVerificationCalls);
            Assert.False(File.Exists(receiptPath));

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
