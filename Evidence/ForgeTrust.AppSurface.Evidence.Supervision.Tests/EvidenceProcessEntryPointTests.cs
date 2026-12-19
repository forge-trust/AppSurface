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

    [Fact]
    public async Task WriteSupervisorFailureAsync_EmitsDiagnosticsInOrderBeforeTheFixedError()
    {
        using var output = new StringWriter();
        var error = SupervisorFailure();

        await EvidenceProcessEntryPoint.WriteSupervisorFailureAsync(output, error);

        var records = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal([error.Failure.ToJson(), error.Message], records);
        Assert.StartsWith("ASEVD410:", records[^1], StringComparison.Ordinal);
        Assert.DoesNotContain("unpublished detail", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteSupervisorFailureAsync_StillWritesTheFixedErrorWhenDiagnosticsFail()
    {
        using var output = new FailFirstWrite();
        var error = SupervisorFailure();

        await EvidenceProcessEntryPoint.WriteSupervisorFailureAsync(output, error);

        Assert.Equal(error.Message + Environment.NewLine, output.ToString());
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
        var directory = Directory.CreateTempSubdirectory("asw-");
        try
        {
            var file = TestPathUtils.PathUnder(directory.FullName, "request.json");
            Assert.False(File.Exists(file) || Directory.Exists(file));
            // The role parser requires a leading slash even on unsupported Windows hosts.
            var requestPath = OperatingSystem.IsWindows() ? new Uri(file).AbsolutePath : file;
            string[] arguments = ["evidence", "supervise", "--request", requestPath];
            Assert.Equal(EvidenceProcessRole.Supervisor, EvidenceProcessRoleParser.Parse(arguments).Role);
            var exitCode = await EvidenceProcessEntryPoint.RunAsync(arguments, console);

            var error = console.ReadErrorString();
            Assert.Equal(1, exitCode);
            Assert.Contains("ASEVD4", error, StringComparison.Ordinal);
            Assert.DoesNotContain(requestPath, error, StringComparison.Ordinal);
            Assert.Empty(console.ReadOutputString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_WorkerMissingControlSocketReturnsClosedFailure()
    {
        var directory = OperatingSystem.IsLinux()
            ? Directory.CreateDirectory(TestPathUtils.PathUnder("/tmp", $"asw-{Guid.NewGuid():N}"))
            : Directory.CreateTempSubdirectory("asw-");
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

    private static EvidenceNativeObservationException SupervisorFailure()
    {
        var failure = new EvidenceNativeObservationFailureLatch();
        failure.Capture(EvidenceNativeObservationPhase.ServerRun, new IOException("unpublished detail"));
        return failure.Rejected();
    }

    private sealed class FailFirstWrite : StringWriter
    {
        private bool _failed;

        public override Task WriteLineAsync(string? value)
        {
            if (_failed) return base.WriteLineAsync(value);
            _failed = true;
            return Task.FromException(new IOException("Diagnostic output unavailable."));
        }
    }
}
