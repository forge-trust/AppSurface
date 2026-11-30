using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Observation.Qualification;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class EvidenceProcessEntryPointTests
{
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
}
