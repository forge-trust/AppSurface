using System.Diagnostics;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Executable contract checks for the optional Unix invocation wrapper.</summary>
public sealed class CoverageFanInScriptTests
{
    [CoverageUnixTheory]
    [InlineData("accepted", "HEAD~1", 0, 2)]
    [InlineData("rejected", "HEAD~1", 1, 2)]
    [InlineData("aggregate-rejected", "HEAD~1", 1, 2)]
    [InlineData("aggregate-rejected", "", 1, 1)]
    [InlineData("canonical-aggregate-rejected", "HEAD~1", 7, 2)]
    [InlineData("canonical-patch-rejected", "HEAD~1", 9, 2)]
    [InlineData("accepted", "", 0, 1)]
    [InlineData("invalid", "HEAD~1", 2, 0)]
    public async Task NativeWrapperRetainsCanonicalReportsAndNeverTurnsAdapterRefusalIntoSuccess(
        string outcome, string diffBase, int expectedExitCode, int expectedGateCalls)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("This Bash fixture must be skipped during discovery on Windows.");
        using var temp = TestDirectory.Create();
        var root = temp.CreateDirectory("repository");
        var scripts = temp.CreateDirectory("repository/scripts");
        var bin = temp.CreateDirectory("bin");
        var coverage = temp.CreateDirectory("coverage");
        var dogfood = TestPathUtils.PathUnder(temp.Path, "fan-in");
        var gateCalls = TestPathUtils.PathUnder(temp.Path, "gate-calls.txt");
        var repo = GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory);
        File.Copy(Path.Join(repo, "scripts", "coverage-gate-fanin.sh"), Path.Join(scripts, "coverage-gate-fanin.sh"));
        // The adapter boundary is simulated here; the real installed workflow is covered by
        // the separate package proof. This fixture exercises the actual shell orchestration.
        var fixtures = TestPathUtils.PathUnder(repo, "Cli", "ForgeTrust.AppSurface.Cli.Tests", "Fixtures", "CoverageFanIn");
        // Execute checkout files so concurrent Linux launches cannot inherit fixture writers.
        File.CreateSymbolicLink(TestPathUtils.PathUnder(bin, "dotnet"), TestPathUtils.PathUnder(fixtures, "dotnet.sh"));
        var cli = TestPathUtils.PathUnder(bin, "appsurface");
        File.CreateSymbolicLink(cli, TestPathUtils.PathUnder(fixtures, "appsurface.sh"));
        var start = new ProcessStartInfo("bash")
        { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.Join(scripts, "coverage-gate-fanin.sh"));
        start.Environment["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        start.Environment["COVERAGE_CLI_PATH"] = cli;
        start.Environment["COVERAGE_DOGFOOD_OUTPUT"] = dogfood;
        start.Environment["COVERAGE_DIRECTORY"] = coverage;
        start.Environment["COVERAGE_FANIN_NATIVE"] = TestPathUtils.PathUnder(temp.Path, "native");
        start.Environment["COVERAGE_GATE_DIFF_BASE"] = diffBase;
        start.Environment["COVERAGE_RUN_SCOPE"] = "fixture";
        start.Environment["COVERAGE_RUN_ID"] = "current-run";
        start.Environment["COVERAGE_RUN_ATTEMPT"] = "1";
        start.Environment["FIXTURE_OUTCOME"] = outcome;
        start.Environment["FIXTURE_GATE_CALLS"] = gateCalls;
        using var process = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
        try { await process.WaitForExitAsync(deadline.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(process.ExitCode == expectedExitCode, (await stdout) + (await stderr));
        var calls = File.Exists(gateCalls) ? File.ReadAllLines(gateCalls) : [];
        Assert.Equal(expectedGateCalls * 2, calls.Length);
        Assert.Equal(expectedGateCalls > 0, File.Exists(Path.Join(coverage, "aggregate-gate", "coverage-gate.json")));
        Assert.Equal(expectedGateCalls == 2, File.Exists(Path.Join(coverage, "coverage-gate.json")));
        if (outcome.StartsWith("canonical-", StringComparison.Ordinal))
        {
            Assert.True(File.Exists(Path.Join(dogfood, "accepted", "acceptance.json")));
            Assert.False(File.Exists(Path.Join(dogfood, "accepted", "rejection.json")));
            using var aggregate = JsonDocument.Parse(File.ReadAllBytes(
                Path.Join(coverage, "aggregate-gate", "coverage-gate.json")));
            Assert.Equal(outcome != "canonical-aggregate-rejected",
                aggregate.RootElement.GetProperty("passed").GetBoolean());
        }
        if (expectedGateCalls == 2)
        {
            Assert.Equal(Path.Join(dogfood, "composed", "coverage.cobertura.xml"), calls[2]);
            Assert.Equal(coverage, calls[3]);
            Assert.True(File.Exists(Path.Join(coverage, "coverage-gate.md")));
            Assert.True(File.Exists(Path.Join(coverage, "coverage-patch-targets.json")));
            Assert.True(File.Exists(Path.Join(coverage, "coverage-patch-targets.md")));
            using var report = JsonDocument.Parse(File.ReadAllBytes(Path.Join(coverage, "coverage-gate.json")));
            Assert.Equal(outcome is not ("rejected" or "canonical-patch-rejected"),
                report.RootElement.GetProperty("passed").GetBoolean());
        }
    }
}
