using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Observation.Qualification;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class EvidenceProcessEntryPointTests
{
    [Fact]
    public void FormatSupervisorSummary_EmitsOnlyTheFixedCanonicalFields()
    {
        var manifest = new EvidenceManifest(EvidencePlan.CurrentContractVersion, "unused-plan-digest",
            EvidenceExecutionVerdict.Incomplete, EvidenceClaimKind.None, EvidenceClaimEligibility.None,
            EvidenceEnvelopeStatus.NotRequired, [], [], [], [], [],
            new EvidenceExecutionMetrics(CleanupCompleted: false, CleanupDiagnostic: "unpublished detail"),
            "unused-manifest-digest");

        var summary = EvidenceProcessEntryPoint.FormatSupervisorSummary(manifest);

        Assert.Equal(
            """{"ClaimKind":"None","CleanupCompleted":false,"Eligibility":"None","ExecutionVerdict":"Incomplete","Mode":"Observation"}""",
            summary);
    }

    [Theory]
    [InlineData(
        "worker",
        "Usage: ForgeTrust.AppSurface.Evidence.Observation.Qualification evidence worker --control <protected-unix-socket>")]
    [InlineData(
        "supervise",
        "Usage: ForgeTrust.AppSurface.Evidence.Observation.Qualification evidence supervise --request <protected-request-file>")]
    public async Task RunAsync_HelpPrintsFixedRoleUsageWithoutExecution(string role, string usage)
    {
        using var console = new FakeInMemoryConsole();

        var exitCode = await EvidenceProcessEntryPoint.RunAsync(["evidence", role, "--help"], console);

        Assert.Equal(0, exitCode);
        Assert.Equal(usage + Environment.NewLine, console.ReadOutputString());
        Assert.Empty(console.ReadErrorString());
    }

    [Fact]
    public async Task RunAsync_ParserRejectionWritesClosedDiagnosticWithoutSuppliedPath()
    {
        using var console = new FakeInMemoryConsole();
        const string invalidPath = "relative-path";

        var exitCode = await EvidenceProcessEntryPoint.RunAsync(
            ["evidence", "worker", "--control", invalidPath],
            console);
        var error = console.ReadErrorString();

        Assert.Equal(1, exitCode);
        Assert.StartsWith("ASEVD402:", error, StringComparison.Ordinal);
        Assert.DoesNotContain(invalidPath, error, StringComparison.Ordinal);
        Assert.Empty(console.ReadOutputString());
    }

    [Fact]
    public async Task RunAsync_UnsupportedOrUnprivilegedSupervisorEntryReturnsClosedFailure()
    {
        using var console = new FakeInMemoryConsole();
        const string requestPath = "/run/appsurface-qualification-test-request.json";
        Assert.False(File.Exists(requestPath) || Directory.Exists(requestPath));

        var exitCode = await EvidenceProcessEntryPoint.RunAsync(
            ["evidence", "supervise", "--request", requestPath],
            console);

        var error = console.ReadErrorString();
        Assert.Equal(1, exitCode);
        Assert.Contains("ASEVD4", error, StringComparison.Ordinal);
        Assert.DoesNotContain(requestPath, error, StringComparison.Ordinal);
        Assert.Empty(console.ReadOutputString());
    }

    [Fact]
    public async Task RunAsync_WorkerMissingControlSocketReturnsClosedFailure()
    {
        var directory = Directory.CreateTempSubdirectory("asw-");
        try
        {
            var controlPath = OperatingSystem.IsLinux()
                ? TestPathUtils.PathUnder(directory.FullName, "missing.sock")
                : $"/run/{directory.Name}/missing.sock";
            using var console = new FakeInMemoryConsole();

            var exitCode = await EvidenceProcessEntryPoint.RunAsync(
                ["evidence", "worker", "--control", controlPath],
                console);
            var error = console.ReadErrorString();

            Assert.Equal(1, exitCode);
            var diagnostic = OperatingSystem.IsLinux()
                ? "Protected worker control or input validation failed."
                : "Linux worker supervision is unavailable on this platform.";
            Assert.StartsWith("ASEVD402: " + diagnostic, error, StringComparison.Ordinal);
            Assert.DoesNotContain(controlPath, error, StringComparison.Ordinal);
            Assert.Empty(console.ReadOutputString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
