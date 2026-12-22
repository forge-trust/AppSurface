using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using CommandException = ForgeTrust.AppSurface.Evidence.Coverage.CoverageExecutionException;

namespace ForgeTrust.AppSurface.Cli.Tests;

[CollectionDefinition("CoverageGate process state", DisableParallelization = true)]
public sealed class CoverageGateProcessStateCollection
{
}

[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-state")]
public sealed class CoverageGateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_RejectsMissingInputBeforeCreatingOrAcquiringOutput(bool existingOutput)
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var output = Path.Join(temp.Path, "reports");
        if (existingOutput) Directory.CreateDirectory(output);
        using var lease = existingOutput ? CoverageArtifactOperationLease.Acquire(output, true) : null;
        var before = existingOutput ? Directory.GetFileSystemEntries(output) : [];
        using var console = new FakeInMemoryConsole();
        var command = new CoverageGateCommand
        {
            CoveragePath = Path.Join(temp.Path, "missing.xml"),
            OutputDirectory = output,
            NoGithubSummary = true
        };

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV001", exception.Message, StringComparison.Ordinal);
        Assert.Equal(existingOutput, Directory.Exists(output));
        if (existingOutput) Assert.Equal(before, Directory.GetFileSystemEntries(output));
    }

    [Fact]
    public async Task EvaluateAsync_Passes_WhenCoverageMeetsThresholds()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <?xml version="1.0" encoding="utf-8"?>
            <coverage lines-covered="90" lines-valid="100" branches-covered="45" branches-valid="50" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 85, 80, false, null);

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        Assert.True(result.Passed);
        Assert.Equal(90, result.LineCoverage.Covered);
        Assert.Equal(100, result.LineCoverage.Valid);
        Assert.Equal(90, result.LineCoverage.Percent);
        Assert.Equal(90, result.BranchCoverage.Percent);
        Assert.True(File.Exists(Path.Join(temp.Path, "coverage-gate.json")));
        Assert.True(File.Exists(Path.Join(temp.Path, "coverage-gate.md")));
        Assert.Contains("\"passed\": true", File.ReadAllText(Path.Join(temp.Path, "coverage-gate.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesReportsAndConsoleOutput_WhenGatePasses()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="95" lines-valid="100" branches-covered="9" branches-valid="10" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 90,
            MinBranch = 80,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        var output = console.ReadOutputString();
        Assert.Contains("Coverage gate PASS", output, StringComparison.Ordinal);
        Assert.Contains("lines 95.00% >= 89.5%", output, StringComparison.Ordinal);
        Assert.Contains("branches 90.00% >= 79.5%", output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Join(temp.Path, "coverage-gate.json")));
        Assert.True(File.Exists(Path.Join(temp.Path, "coverage-gate.md")));
    }

    [Fact]
    public async Task ExecuteAsync_WritesPatchLineAndBranchThresholds_WhenDiffBaseIsConfigured()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        Directory.CreateDirectory(Path.Join(temp.Path, "src"));
        File.WriteAllText(Path.Join(temp.Path, "src", "Foo.cs"), "base" + Environment.NewLine);
        await RunGitAsync(temp.Path, "init");
        await RunGitAsync(temp.Path, "config", "user.email", "tests@example.invalid");
        await RunGitAsync(temp.Path, "config", "user.name", "AppSurface Tests");
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "base");
        await File.AppendAllTextAsync(Path.Join(temp.Path, "src", "Foo.cs"), "changed" + Environment.NewLine);
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "change");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="2" branches-valid="2">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="2" hits="1" branch="true" condition-coverage="100% (2/2)" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var previous = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(temp.Path);
            var command = new CoverageGateCommand
            {
                CoveragePath = coverage,
                OutputDirectory = temp.Path,
                MinLine = 100,
                MinBranch = 100,
                DiffBase = "HEAD~1",
                MinPatchLine = 100,
                MinPatchBranch = 100,
                PatchLineModeOption = "CoDeCoV",
                NoGithubSummary = true
            };
            using var console = new FakeInMemoryConsole();

            await command.ExecuteAsync(console, CancellationToken.None);

            var output = console.ReadOutputString();
            Assert.Contains("patch lines 100.00% >= 99.5%", output, StringComparison.Ordinal);
            Assert.Contains("patch branches 100.00% >= 99.5%", output, StringComparison.Ordinal);
            Assert.Contains("Patch targets:", output, StringComparison.Ordinal);
            Assert.Contains("coverage-patch-targets.json", output, StringComparison.Ordinal);
            Assert.Contains("Patch line mode: codecov", File.ReadAllText(Path.Join(temp.Path, "coverage-gate.md")), StringComparison.Ordinal);
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }

    [Theory]
    [InlineData("Café.cs", true)]
    [InlineData("Widget File.cs", false)]
    public async Task ExecuteAsync_MeasuresPatchForRealGitPath(string fileName, bool quoted)
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-path-");
        var sourcePath = TestPathUtils.PathUnder(temp.Path, "b", fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "base\n");
        await RunGitAsync(temp.Path, "init");
        await RunGitAsync(temp.Path, "config", "user.email", "tests@example.invalid");
        await RunGitAsync(temp.Path, "config", "user.name", "AppSurface Tests");
        await RunGitAsync(temp.Path, "config", "core.quotePath", quoted ? "true" : "false");
        await RunGitAsync(temp.Path, "config", "core.precomposeUnicode", "true");
        await RunGitAsync(temp.Path, "config", "diff.noprefix", "true");
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "base");
        await File.AppendAllTextAsync(sourcePath, "changed\n");
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "change");

        var diff = await GitDiffReader.ReadDiffAsync(temp.Path, "HEAD~1", CancellationToken.None);
        Assert.Contains(quoted ? "+++ \"b/b/Caf\\303\\251.cs\"" : $"+++ b/b/{fileName}\t",
            diff, StringComparison.Ordinal);
        var coverage = temp.WriteCoverage($"""
            <coverage lines-covered="1" lines-valid="1" branches-covered="2" branches-valid="2">
              <packages><package name="Example"><classes>
                <class name="Example.Subject" filename="b/{fileName}"><lines>
                  <line number="2" hits="1" branch="true" condition-coverage="100% (2/2)" />
                </lines></class>
              </classes></package></packages>
            </coverage>
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 0,
            MinBranch = 0,
            DiffBase = "HEAD~1",
            MinPatchLine = 100,
            MinPatchBranch = 100,
            RepositoryRoot = temp.Path,
            NoGithubSummary = true,
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        using var report = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Join(temp.Path, "coverage-gate.json")));
        Assert.Equal(1, report.RootElement.GetProperty("patchLine").GetProperty("changed").GetInt32());
        Assert.Equal(1, report.RootElement.GetProperty("patchLine").GetProperty("measurable").GetInt32());
        Assert.Equal(1, report.RootElement.GetProperty("patchBranch").GetProperty("changed").GetInt32());
        Assert.Equal(2, report.RootElement.GetProperty("patchBranch").GetProperty("measurable").GetInt32());
        Assert.Equal(100m, report.RootElement.GetProperty("patchLine").GetProperty("percent").GetDecimal());
        Assert.Equal(100m, report.RootElement.GetProperty("patchBranch").GetProperty("percent").GetDecimal());
    }

    [Fact]
    public async Task ExecuteAsync_ParsesMixedCaseMeasurablePatchLineMode_WhenDiffBaseIsConfigured()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        Directory.CreateDirectory(Path.Join(temp.Path, "src"));
        File.WriteAllText(Path.Join(temp.Path, "src", "Foo.cs"), "base" + Environment.NewLine);
        await RunGitAsync(temp.Path, "init");
        await RunGitAsync(temp.Path, "config", "user.email", "tests@example.invalid");
        await RunGitAsync(temp.Path, "config", "user.name", "AppSurface Tests");
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "base");
        await File.AppendAllTextAsync(Path.Join(temp.Path, "src", "Foo.cs"), "changed" + Environment.NewLine);
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "change");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="2">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="2" hits="1" branch="true" condition-coverage="50% (1/2)" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var previous = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(temp.Path);
            var command = new CoverageGateCommand
            {
                CoveragePath = coverage,
                OutputDirectory = temp.Path,
                MinLine = 100,
                MinBranch = 0,
                DiffBase = "HEAD~1",
                MinPatchLine = 100,
                PatchLineModeOption = "MeAsUrAbLe",
                NoGithubSummary = true,
            };
            using var console = new FakeInMemoryConsole();

            await command.ExecuteAsync(console, CancellationToken.None);

            Assert.Contains("patch lines 100.00% >= 99.5%", console.ReadOutputString(), StringComparison.Ordinal);
            Assert.Contains("\"patchLineMode\": \"measurable\"", File.ReadAllText(Path.Join(temp.Path, "coverage-gate.json")), StringComparison.Ordinal);
            Assert.Contains("Patch line mode: measurable", File.ReadAllText(Path.Join(temp.Path, "coverage-gate.md")), StringComparison.Ordinal);
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }

    [Fact]
    public async Task GitDiffReader_UsesOriginalPinnedCommitWhenLocalReplacementExists()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-replace-");
        var source = Path.Join(temp.Path, "Decision.cs");
        await File.WriteAllTextAsync(source, "baseline\n");
        await RunGitAsync(temp.Path, "init");
        await RunGitAsync(temp.Path, "config", "user.email", "tests@example.invalid");
        await RunGitAsync(temp.Path, "config", "user.name", "AppSurface Tests");
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "base");
        await File.AppendAllTextAsync(source, "changed\n");
        await RunGitAsync(temp.Path, "commit", "-am", "change");
        await RunGitAsync(temp.Path, "replace", "HEAD", "HEAD~1");

        var patch = await GitDiffReader.ReadDiffAsync(temp.Path, "HEAD~1", CancellationToken.None);

        Assert.Contains("+changed", patch, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ThrowsDiagnostic_WhenGateFails_AfterWritingReports()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="79" lines-valid="100" branches-covered="8" branches-valid="10" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 80,
            MinBranch = 80,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV020", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Coverage gate FAIL", console.ReadOutputString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Join(temp.Path, "coverage-gate.json")));
        Assert.True(File.Exists(Path.Join(temp.Path, "coverage-gate.md")));
    }

    [Fact]
    public async Task ExecuteAsync_RejectsBlankCoveragePath_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var command = new CoverageGateCommand
        {
            CoveragePath = "  ",
            OutputDirectory = temp.Path,
            MinLine = 0,
            MinBranch = 0,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV001", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsInvalidCoveragePath_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var command = new CoverageGateCommand
        {
            CoveragePath = "coverage\0.cobertura.xml",
            OutputDirectory = temp.Path,
            MinLine = 0,
            MinBranch = 0,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV001", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsInvalidOutputPath_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = "coverage-output\0",
            MinLine = 0,
            MinBranch = 0,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV009", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(100.01)]
    public async Task ExecuteAsync_RejectsInvalidThresholds_WithDiagnostic(decimal threshold)
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = threshold,
            MinBranch = 0,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV007", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(100.01)]
    public async Task ExecuteAsync_RejectsInvalidBranchThresholds_WithDiagnostic(decimal threshold)
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 0,
            MinBranch = threshold,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV007", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--min-branch", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(100.01)]
    public async Task ExecuteAsync_RejectsInvalidTolerance_WithDiagnostic(decimal tolerance)
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 0,
            MinBranch = 0,
            Tolerance = tolerance,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV007", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--tolerance", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task ExecuteAsync_AcceptsToleranceRangeBoundaries(decimal tolerance)
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            Tolerance = tolerance,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        Assert.Contains("Coverage gate PASS", console.ReadOutputString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(100.01)]
    public async Task ExecuteAsync_RejectsInvalidPatchThresholds_WithDiagnostic(decimal threshold)
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 0,
            MinBranch = 0,
            DiffBase = "origin/main",
            MinPatchLine = threshold,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV007", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--min-patch-line", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(100.01)]
    public async Task ExecuteAsync_RejectsInvalidPatchBranchThresholds_WithDiagnostic(decimal threshold)
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 0,
            MinBranch = 0,
            DiffBase = "origin/main",
            MinPatchBranch = threshold,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV007", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--min-patch-branch", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_FailsGate_WhenCoverageIsBelowThreshold()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage line-rate="0.745" branch-rate="0.5" lines-covered="149" lines-valid="200" branches-covered="1" branches-valid="2" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 75.5m, 40, false, null, null, 0.5m);

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        var markdown = CoverageGateReportWriter.RenderMarkdown(result);

        Assert.False(result.Passed);
        Assert.Equal(74.5m, result.LineCoverage.Percent);
        Assert.Contains("# Coverage Gate: FAIL", markdown, StringComparison.Ordinal);
        Assert.Contains("| Lines | 74.50% (149/200) | 75% | fail |", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_UsesCounts_WhenRateAndCountsDisagree()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage line-rate="0.9" branch-rate="0.9" lines-covered="1" lines-valid="100" branches-covered="1" branches-valid="10" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 85, 75, false, null);

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        var markdown = CoverageGateReportWriter.RenderMarkdown(result);

        Assert.False(result.Passed);
        Assert.Equal(1, result.LineCoverage.Percent);
        Assert.Equal(10, result.BranchCoverage.Percent);
        Assert.Contains("| Lines | 1.00% (1/100) | 84.5% | fail |", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_RateOnlyCoverage_RendersCountsAsUnavailable()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage line-rate="0.9" branch-rate="0.8" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 85, 75, false, null);

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        var markdown = CoverageGateReportWriter.RenderMarkdown(result);
        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        Assert.True(result.Passed);
        Assert.Null(result.LineCoverage.Covered);
        Assert.Null(result.LineCoverage.Valid);
        Assert.Equal(90, result.LineCoverage.Percent);
        Assert.Contains("| Lines | 90.00% (count unavailable) | 84.5% | pass |", markdown, StringComparison.Ordinal);
        Assert.Contains("\"covered\": null", File.ReadAllText(Path.Join(temp.Path, "coverage-gate.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteAsync_RendersToleranceAdjustedThresholdsInArtifacts()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = Path.Join(temp.Path, "coverage.cobertura.xml");
        var request = new CoverageGateRequest(coverage, temp.Path, 100, 100, false, null, null, 0.5m);
        var result = new CoverageGateResult(
            coverage,
            new CoverageMetric(199, 200, 99.5m),
            new CoverageMetric(199, 200, 99.5m),
            100,
            100,
            true,
            Path.Join(temp.Path, "coverage-gate.json"),
            Path.Join(temp.Path, "coverage-gate.md"),
            100,
            new PatchLineCoverageMetric("origin/main", 2, 2, 1, 99.5m),
            100,
            new PatchBranchCoverageMetric("origin/main", 2, 2, 1, 99.5m),
            null,
            0.5m);

        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        var markdown = File.ReadAllText(result.MarkdownReportPath);
        var json = File.ReadAllText(result.JsonReportPath);
        Assert.Contains("Tolerance: 0.5%", markdown, StringComparison.Ordinal);
        Assert.Contains("| Lines | 99.50% (199/200) | 99.5% | pass |", markdown, StringComparison.Ordinal);
        Assert.Contains("| Branches | 99.50% (199/200) | 99.5% | pass |", markdown, StringComparison.Ordinal);
        Assert.Contains("| Patch lines | 99.50% (1/2 measurable, 2 changed) | 99.5% | pass |", markdown, StringComparison.Ordinal);
        Assert.Contains("| Patch branches | 99.50% (1/2 measurable, 2 changed) | 99.5% | pass |", markdown, StringComparison.Ordinal);
        Assert.Contains("\"tolerancePercent\": 0.5", json, StringComparison.Ordinal);
        Assert.Contains("\"thresholds\": {\n    \"line\": 100", json, StringComparison.Ordinal);
        Assert.Contains("\"effectiveThresholds\": {\n    \"line\": 99.5", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_ComputesPatchLineCoverage_FromChangedMeasurableLines()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="100" lines-valid="100" branches-covered="10" branches-valid="10">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="11" hits="1" />
                        <line number="12" hits="0" />
                        <line number="20" hits="1" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            95,
            85,
            false,
            null,
            new CoveragePatchRequest(temp.Path, "origin/main", 50, _ => Task.FromResult("""
                diff --git a/src/Foo.cs b/src/Foo.cs
                index 0000000..1111111 100644
                --- a/src/Foo.cs
                +++ b/src/Foo.cs
                @@ -10,0 +11,3 @@
                +covered
                +uncovered
                +not measurable
                @@ -19,0 +20,1 @@
                +covered elsewhere
                diff --git a/README.md b/README.md
                index 0000000..1111111 100644
                --- a/README.md
                +++ b/README.md
                @@ -1,0 +1,1 @@
                +docs
                """)));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        Assert.True(result.Passed);
        Assert.NotNull(result.PatchLineCoverage);
        Assert.Equal(5, result.PatchLineCoverage.ChangedLines);
        Assert.Equal(3, result.PatchLineCoverage.MeasurableLines);
        Assert.Equal(2, result.PatchLineCoverage.CoveredLines);
        Assert.Equal(66.6667m, result.PatchLineCoverage.Percent);

        var markdown = File.ReadAllText(Path.Join(temp.Path, "coverage-gate.md"));
        var json = File.ReadAllText(Path.Join(temp.Path, "coverage-gate.json"));
        Assert.Contains("| Patch lines | 66.67% (2/3 measurable, 5 changed) | 49.5% | pass |", markdown, StringComparison.Ordinal);
        Assert.Contains("\"patchLine\": 50", json, StringComparison.Ordinal);
        Assert.Contains("\"measurable\": 3", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteAsync_WritesDeterministicAgentTargets_FromTheSharedPatchAnalysis()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="2" branches-covered="2" branches-valid="4">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Zebra" filename="src/Zebra.cs">
                      <lines>
                        <line number="1" hits="0" branch="true" condition-coverage="50% (1/2)" />
                      </lines>
                    </class>
                    <class name="Example.Alpha" filename="src/Alpha.cs">
                      <lines>
                        <line number="10" hits="1" branch="true" condition-coverage="50% (1/2)" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            0,
            0,
            false,
            null,
            new CoveragePatchRequest(
                temp.Path,
                "origin/main",
                null,
                _ => Task.FromResult("""
                    diff --git a/src/Zebra.cs b/src/Zebra.cs
                    index 0000000..1111111 100644
                    --- a/src/Zebra.cs
                    +++ b/src/Zebra.cs
                    @@ -0,0 +1,1 @@
                    +zero hit
                    diff --git a/src/Alpha.cs b/src/Alpha.cs
                    index 0000000..1111111 100644
                    --- a/src/Alpha.cs
                    +++ b/src/Alpha.cs
                    @@ -9,0 +10,2 @@
                    +partial condition
                    +not measured
                    """),
                LineMode: PatchLineMode.Codecov));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        Assert.NotNull(result.PatchAnalysis);
        Assert.Equal(3, result.PatchAnalysis.Lines.Count);
        Assert.Equal(2, result.PatchAnalysis.Metrics.LineCoverage.MeasurableLines);
        Assert.Equal(0, result.PatchAnalysis.Metrics.LineCoverage.CoveredLines);

        var json = File.ReadAllText(result.PatchTargetsJsonPath!);
        var markdown = File.ReadAllText(result.PatchTargetsMarkdownPath!);
        Assert.Contains("\"schemaVersion\": 1", json, StringComparison.Ordinal);
        Assert.Contains("\"notMeasured\": 1", json, StringComparison.Ordinal);
        Assert.Contains("\"notMeasuredSamplesTruncated\": false", json, StringComparison.Ordinal);
        Assert.Contains("\"path\": \"src/Alpha.cs\"", json, StringComparison.Ordinal);
        Assert.Contains("\"path\": \"src/Zebra.cs\"", json, StringComparison.Ordinal);
        Assert.True(json.IndexOf("src/Alpha.cs", StringComparison.Ordinal) < json.IndexOf("src/Zebra.cs", StringComparison.Ordinal));
        Assert.Contains("\"partial-condition\"", json, StringComparison.Ordinal);
        Assert.Contains("\"uncovered-line\"", json, StringComparison.Ordinal);
        Assert.Contains("\"patchLine\"", json, StringComparison.Ordinal);
        Assert.Contains("\"patchBranch\"", json, StringComparison.Ordinal);
        Assert.Contains("\"reason\": \"not-reported-by-cobertura\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("zero hit", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", markdown, StringComparison.Ordinal);
        Assert.Contains("| Line | Reasons | Line covered | Conditions | Gate dimensions |", markdown, StringComparison.Ordinal);
        Assert.True(markdown.IndexOf("## `src/Alpha.cs`", StringComparison.Ordinal) < markdown.IndexOf("## `src/Zebra.cs`", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WriteAsync_RemovesStalePatchTargets_WhenPatchEvaluationIsInactive()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var staleJson = Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsJson);
        var staleMarkdown = Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsMarkdown);
        var unrelated = Path.Join(temp.Path, "unrelated.txt");
        File.WriteAllText(staleJson, "stale target queue");
        File.WriteAllText(staleMarkdown, "stale target brief");
        File.WriteAllText(unrelated, "must remain");
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null);

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        Assert.False(File.Exists(staleJson));
        Assert.False(File.Exists(staleMarkdown));
        Assert.Equal("must remain", File.ReadAllText(unrelated));
    }

    [Fact]
    public async Task WriteAsync_BoundsNonMeasuredSamplesInPatchTargetArtifacts()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var source = new PatchDiffSourceReport(
            PatchDiffSourceKind.GitBase,
            "origin/main",
            "origin/main",
            null,
            1,
            "abc",
            false,
            false);
        var lines = Enumerable.Range(1, 11)
            .Select(line => new PatchCoverageLine("src/Unmeasured.cs", line, false, null, null, null))
            .ToArray();
        var metrics = new PatchCoverageMetrics(
            source,
            new PatchLineCoverageMetric("origin/main", 11, 0, 0, 100),
            new PatchBranchCoverageMetric("origin/main", 11, 0, 0, 100));
        var analysis = new PatchCoverageAnalysis(source, PatchLineMode.Measurable, lines, metrics);
        var result = new CoverageGateResult(
            coverage,
            new CoverageMetric(1, 1, 100),
            new CoverageMetric(1, 1, 100),
            0,
            0,
            true,
            Path.Join(temp.Path, CoverageGateArtifactNames.Json),
            Path.Join(temp.Path, CoverageGateArtifactNames.Markdown),
            PatchAnalysis: analysis,
            PatchTargetsJsonPath: Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsJson),
            PatchTargetsMarkdownPath: Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsMarkdown));
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null);

        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        var json = File.ReadAllText(result.PatchTargetsJsonPath!);
        var markdown = File.ReadAllText(result.PatchTargetsMarkdownPath!);
        Assert.Contains("\"notMeasuredSamplesTruncated\": true", json, StringComparison.Ordinal);
        Assert.Equal(10, json.Split("not-reported-by-cobertura", StringSplitOptions.None).Length - 1);
        Assert.Contains("1 additional non-measured changed line(s) omitted.", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteAsync_RendersPatchTargetMarkdownAsSafeCodeSpans()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("<coverage lines-covered=\"1\" lines-valid=\"1\" branches-covered=\"1\" branches-valid=\"1\" />");
        var source = new PatchDiffSourceReport(
            PatchDiffSourceKind.File,
            "patch label\r\n## injected heading",
            null,
            "patch.diff",
            1,
            "abc",
            false,
            true);
        var lines = new[]
        {
            new PatchCoverageLine("`src/[Target].cs`", 12, true, false, 0, 1),
        };
        var metrics = new PatchCoverageMetrics(
            source,
            new PatchLineCoverageMetric(null, 1, 1, 0, 0),
            new PatchBranchCoverageMetric(null, 1, 1, 0, 0));
        var analysis = new PatchCoverageAnalysis(source, PatchLineMode.Codecov, lines, metrics);
        var result = new CoverageGateResult(
            coverage,
            new CoverageMetric(1, 1, 100),
            new CoverageMetric(1, 1, 100),
            0,
            0,
            true,
            Path.Join(temp.Path, CoverageGateArtifactNames.Json),
            Path.Join(temp.Path, CoverageGateArtifactNames.Markdown),
            PatchAnalysis: analysis,
            PatchTargetsJsonPath: Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsJson),
            PatchTargetsMarkdownPath: Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsMarkdown));
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null);

        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        var markdown = File.ReadAllText(result.PatchTargetsMarkdownPath!);
        Assert.Contains("Patch label: patch label## injected heading", markdown, StringComparison.Ordinal);
        Assert.Contains("## `` `src/[Target].cs` ``", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("\n## injected heading", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteAsync_RejectsLinkedOutputAncestorWithoutCreatingExternalArtifacts()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("<coverage lines-covered=\"1\" lines-valid=\"1\" branches-covered=\"1\" branches-valid=\"1\" />");
        var external = Path.Join(temp.Path, "external");
        var linkedOutputParent = Path.Join(temp.Path, "linked-output");
        Directory.CreateDirectory(external);
        Directory.CreateSymbolicLink(linkedOutputParent, external);
        var output = Path.Join(linkedOutputParent, "reports");
        var request = new CoverageGateRequest(coverage, output, 0, 0, false, null);
        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None));

        Assert.Contains("ASCOV019", exception.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Join(external, "reports")));
    }

    [Fact]
    public async Task WriteAsync_UsesRetainedOutputDirectory_WhenPathIsRelinkedAfterPreflight()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("<coverage lines-covered=\"1\" lines-valid=\"1\" branches-covered=\"1\" branches-valid=\"1\" />");
        var output = Path.Join(temp.Path, "guarded-output");
        var parkedOutput = Path.Join(temp.Path, "parked-output");
        var external = Path.Join(temp.Path, "external");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(external);
        var request = new CoverageGateRequest(coverage, output, 0, 0, false, null);
        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        var relinked = false;

        try
        {
            await CoverageGateReportWriter.WriteAsync(
                result,
                request,
                CancellationToken.None,
                beforeArtifactWrite: () =>
                {
                    Directory.Move(output, parkedOutput);
                    Directory.CreateSymbolicLink(output, external);
                    relinked = true;
                });

            Assert.True(File.Exists(Path.Join(parkedOutput, CoverageGateArtifactNames.Json)));
            Assert.True(File.Exists(Path.Join(parkedOutput, CoverageGateArtifactNames.Markdown)));
            Assert.False(File.Exists(Path.Join(external, CoverageGateArtifactNames.Json)));
            Assert.False(File.Exists(Path.Join(external, CoverageGateArtifactNames.Markdown)));
        }
        finally
        {
            if (relinked)
            {
                Directory.Delete(output);
                Directory.Move(parkedOutput, output);
            }
        }
    }

    [Fact]
    public async Task WriteAsync_RejectsLinkedPatchTargetWithoutTouchingExternalFile()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages><package name="Example"><classes><class name="Example.Foo" filename="src/Foo.cs"><lines>
                <line number="1" hits="0" />
              </lines></class></classes></package></packages>
            </coverage>
            """);
        var external = Path.Join(temp.Path, "external-sentinel.txt");
        File.WriteAllText(external, "external sentinel");
        File.CreateSymbolicLink(Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsJson), external);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            0,
            0,
            false,
            null,
            new CoveragePatchRequest(temp.Path, "origin/main", null, _ => Task.FromResult("""
                diff --git a/src/Foo.cs b/src/Foo.cs
                index 0000000..1111111 100644
                --- a/src/Foo.cs
                +++ b/src/Foo.cs
                @@ -0,0 +1,1 @@
                +uncovered
                """)));
        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None));

        Assert.Contains("ASCOV019", exception.Message, StringComparison.Ordinal);
        Assert.Equal("external sentinel", File.ReadAllText(external));
    }

    [Fact]
    public async Task WriteAsync_AtomicallyReplacesHardLinkedPatchTargetWithoutTouchingExternalFile()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages><package name="Example"><classes><class name="Example.Foo" filename="src/Foo.cs"><lines>
                <line number="1" hits="0" />
              </lines></class></classes></package></packages>
            </coverage>
            """);
        var external = Path.Join(temp.Path, "external-sentinel.txt");
        var target = Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsJson);
        File.WriteAllText(external, "external sentinel");
        Assert.Equal(0, CreateHardLink(external, target));
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            0,
            0,
            false,
            null,
            new CoveragePatchRequest(temp.Path, "origin/main", null, _ => Task.FromResult("""
                diff --git a/src/Foo.cs b/src/Foo.cs
                index 0000000..1111111 100644
                --- a/src/Foo.cs
                +++ b/src/Foo.cs
                @@ -0,0 +1,1 @@
                +uncovered
                """)));
        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        Assert.Equal("external sentinel", File.ReadAllText(external));
        Assert.Contains("\"schemaVersion\": 1", File.ReadAllText(target), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteAsync_RejectsTargetDirectoryDuringNonPatchCleanup()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var targetDirectory = Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsJson);
        Directory.CreateDirectory(targetDirectory);
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null);
        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None));

        Assert.Contains("ASCOV019", exception.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(targetDirectory));
        Assert.False(File.Exists(Path.Join(temp.Path, CoverageGateArtifactNames.Json)));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, ".*.tmp"));
    }

    [Fact]
    public async Task WriteAsync_RemovesTemporaryArtifact_WhenCanceled()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null);
        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        var report = Path.Join(temp.Path, CoverageGateArtifactNames.Json);
        File.WriteAllText(report, "existing report");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CoverageGateReportWriter.WriteAsync(result, request, cancellation.Token));

        Assert.Empty(Directory.EnumerateFiles(temp.Path, ".*.tmp"));
        Assert.Equal("existing report", File.ReadAllText(report));
    }

    [Fact]
    public async Task EvaluateAsync_DefaultPatchLineMode_PreservesHitsOnlyCoverage()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="1" hits="1" branch="true" condition-coverage="50% (1/2)" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            0,
            0,
            false,
            null,
            new CoveragePatchRequest(temp.Path, "origin/main", 100, _ => Task.FromResult("""
                diff --git a/src/Foo.cs b/src/Foo.cs
                index 0000000..1111111 100644
                --- a/src/Foo.cs
                +++ b/src/Foo.cs
                @@ -0,0 +1,1 @@
                +changed
                """)));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.Equal(PatchLineMode.Measurable, request.PatchCoverage?.LineMode);
        Assert.Equal(1, result.PatchLineCoverage?.CoveredLines);

        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        var targets = File.ReadAllText(result.PatchTargetsJsonPath!);
        Assert.Contains("\"partial-condition\"", targets, StringComparison.Ordinal);
        Assert.Contains("\"patchBranch\"", targets, StringComparison.Ordinal);
        Assert.DoesNotContain("\"patchLine\"", targets, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_CodecovMode_CountsPartialConditionLinesAsUncovered()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="1" hits="1" branch="true" condition-coverage="50% (1/2)" />
                        <line number="2" hits="1" branch="true" condition-coverage="100% (2/2)" />
                        <line number="3" hits="1" />
                        <line number="4" hits="0" branch="true" condition-coverage="100% (2/2)" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            0,
            0,
            false,
            null,
            new CoveragePatchRequest(
                temp.Path,
                "origin/main",
                50,
                _ => Task.FromResult("""
                    diff --git a/src/Foo.cs b/src/Foo.cs
                    index 0000000..1111111 100644
                    --- a/src/Foo.cs
                    +++ b/src/Foo.cs
                    @@ -0,0 +1,4 @@
                    +partial
                    +full
                    +no branch data
                    +zero hits
                    """),
                LineMode: PatchLineMode.Codecov));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        Assert.Equal(2, result.PatchLineCoverage?.CoveredLines);
        Assert.Equal(50, result.PatchLineCoverage?.Percent);
        Assert.Contains("\"patchLineMode\": \"codecov\"", File.ReadAllText(result.JsonReportPath), StringComparison.Ordinal);
        Assert.Contains("Patch line mode: codecov", File.ReadAllText(result.MarkdownReportPath), StringComparison.Ordinal);
        var targets = File.ReadAllText(result.PatchTargetsJsonPath!);
        Assert.DoesNotContain("\"line\": 2", targets, StringComparison.Ordinal);
        Assert.DoesNotContain("\"line\": 3", targets, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_CodecovMode_FailsThePatchThresholdForPartialConditionCoverage()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="2">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="1" hits="1" branch="true" condition-coverage="50% (1/2)" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            0,
            0,
            false,
            null,
            new CoveragePatchRequest(
                temp.Path,
                "origin/main",
                1,
                _ => Task.FromResult("""
                    diff --git a/src/Foo.cs b/src/Foo.cs
                    index 0000000..1111111 100644
                    --- a/src/Foo.cs
                    +++ b/src/Foo.cs
                    @@ -0,0 +1,1 @@
                    +partial
                    """),
                LineMode: PatchLineMode.Codecov));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.False(result.Passed);
        Assert.Equal(0, result.PatchLineCoverage?.CoveredLines);
        Assert.Equal(0, result.PatchLineCoverage?.Percent);
    }

    [Fact]
    public async Task EvaluateAsync_RejectsUndefinedPatchLineMode()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="1" hits="1" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoveragePatchRequest(
            temp.Path,
            "origin/main",
            100,
            LineMode: (PatchLineMode)999);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => PatchCoverageEvaluator.EvaluateAsync(
                coverage,
                request,
                string.Empty,
                CancellationToken.None));

        Assert.Contains("ASCOV017", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--patch-line-mode", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("src/Foo.cs ", false)]
    [InlineData("src/Foo.cs ", true)]
    [InlineData(" src/Foo.cs", false)]
    [InlineData(" src/Foo.cs", true)]
    [InlineData(" src/Foo.cs ", false)]
    [InlineData(" src/Foo.cs ", true)]
    public async Task EvaluateAsync_PreservesFilenameWhitespaceInsteadOfMatchingTrimmedSibling(
        string filename, bool changedFileCovered)
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage($"""
            <coverage lines-covered="1" lines-valid="2" branches-covered="1" branches-valid="1">
              <packages><package name="Example"><classes>
                <class name="TrimmedSibling" filename="{filename.Trim()}">
                  <lines><line number="1" hits="{(changedFileCovered ? 0 : 1)}" /></lines>
                </class>
                <class name="ChangedFile" filename="{filename}">
                  <lines><line number="1" hits="{(changedFileCovered ? 1 : 0)}" /></lines>
                </class>
              </classes></package></packages>
            </coverage>
            """);
        var diff = $"diff --git a/{filename} b/{filename}\n--- a/{filename}\t\n+++ b/{filename}\t\n@@ -1 +1 @@\n-old\n+new\n";
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null,
            new CoveragePatchRequest(temp.Path, "origin/main", 95, _ => Task.FromResult(diff),
                LineMode: PatchLineMode.Codecov));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.Equal(changedFileCovered, result.Passed);
        Assert.Equal(1, result.PatchLineCoverage?.ChangedLines);
        Assert.Equal(1, result.PatchLineCoverage?.MeasurableLines);
        Assert.Equal(changedFileCovered ? 1 : 0, result.PatchLineCoverage?.CoveredLines);
        Assert.Equal(changedFileCovered ? 100 : 0, result.PatchLineCoverage?.Percent);
    }

    [Theory]
    [InlineData("measurable")]
    [InlineData("codecov")]
    public async Task EvaluateAsync_ExcludesChangedLinesMissingFromCobertura_InEveryMode(string modeName)
    {
        var mode = Enum.Parse<PatchLineMode>(modeName, ignoreCase: true);
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="1" hits="1" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            0,
            0,
            false,
            null,
            new CoveragePatchRequest(
                temp.Path,
                "origin/main",
                100,
                _ => Task.FromResult("""
                    diff --git a/src/Foo.cs b/src/Foo.cs
                    index 0000000..1111111 100644
                    --- a/src/Foo.cs
                    +++ b/src/Foo.cs
                    @@ -0,0 +1,2 @@
                    +covered
                    +missing from Cobertura
                    """),
                LineMode: mode));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.Equal(2, result.PatchLineCoverage?.ChangedLines);
        Assert.Equal(1, result.PatchLineCoverage?.MeasurableLines);
        Assert.Equal(1, result.PatchLineCoverage?.CoveredLines);
    }

    [Theory]
    [InlineData("measurable")]
    [InlineData("codecov")]
    public async Task EvaluateAsync_PassesWithNoMeasurableChangedLines_InEveryMode(string modeName)
    {
        var mode = Enum.Parse<PatchLineMode>(modeName, ignoreCase: true);
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            0,
            0,
            false,
            null,
            new CoveragePatchRequest(
                temp.Path,
                "origin/main",
                100,
                _ => Task.FromResult("""
                    diff --git a/Tests/FooTests.cs b/Tests/FooTests.cs
                    index 0000000..1111111 100644
                    --- a/Tests/FooTests.cs
                    +++ b/Tests/FooTests.cs
                    @@ -0,0 +1,1 @@
                    +test-only
                    """),
                LineMode: mode));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.True(result.Passed);
        Assert.Equal(0, result.PatchLineCoverage?.MeasurableLines);
        Assert.Equal(100, result.PatchLineCoverage?.Percent);

        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        var targets = File.ReadAllText(result.PatchTargetsJsonPath!);
        Assert.Contains("\"targets\": []", targets, StringComparison.Ordinal);
        Assert.True(File.Exists(result.PatchTargetsMarkdownPath));
    }

    [Fact]
    public async Task ExecuteAsync_RejectsUnknownPatchLineMode_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            PatchLineModeOption = "unknown",
            NoGithubSummary = true,
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV017", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--patch-line-mode", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsPatchLineModeWithoutPatchSource()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            PatchLineModeOption = "codecov",
            NoGithubSummary = true,
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV018", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--patch-line-mode", exception.Message, StringComparison.Ordinal);
        Assert.Contains("patch diff source", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldEvaluateSelectedRazorWireProofSourceFromDiffFile()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var selectedSource = RazorWireCoverageProofSources.SelectCoveredSource(
            [RazorWireCoverageProofSources.All[0].Replace('/', '\\')]);
        var sourcePath = Path.Join(temp.Path, selectedSource);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "public static class ExportSourceResolver { }\n");

        var coverage = temp.WriteCoverage($$"""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages>
                <package name="ForgeTrust.RazorWire.Cli">
                  <classes>
                    <class name="ForgeTrust.RazorWire.Cli.ExportSourceResolver" filename="{{selectedSource.Replace('/', '\\')}}">
                      <lines>
                        <line number="10" hits="1" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var diffFile = Path.Join(temp.Path, "razorwire-proof.diff");
        await File.WriteAllTextAsync(diffFile, $$"""
            diff --git a/{{selectedSource}} b/{{selectedSource}}
            index 0000000..1111111 100644
            --- a/{{selectedSource}}
            +++ b/{{selectedSource}}
            @@ -9,0 +10,1 @@
            +covered RazorWire source
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            RepositoryRoot = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffFile = diffFile,
            MinPatchLine = 100,
            NoGithubSummary = true,
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        Assert.Contains("patch lines 100.00% >= 99.5%", console.ReadOutputString(), StringComparison.Ordinal);
        var markdown = await File.ReadAllTextAsync(Path.Join(temp.Path, "coverage-gate.md"));
        Assert.Contains("Patch source: file", markdown, StringComparison.Ordinal);
        Assert.Contains("1/1 measurable, 1 changed", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_ComputesPatchLineAndBranchCoverage_ConsistentWithFullCoverage()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="3" lines-valid="4" branches-covered="3" branches-valid="4">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="1" hits="1" branch="true" condition-coverage="100% (2/2)" />
                        <line number="2" hits="0" branch="true" condition-coverage="50% (1/2)" />
                        <line number="3" hits="1" />
                        <line number="4" hits="1" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            75,
            75,
            false,
            null,
            new CoveragePatchRequest(
                temp.Path,
                "origin/main",
                75,
                _ => Task.FromResult("""
                    diff --git a/src/Foo.cs b/src/Foo.cs
                    index 0000000..1111111 100644
                    --- a/src/Foo.cs
                    +++ b/src/Foo.cs
                    @@ -0,0 +1,4 @@
                    +covered branch line
                    +uncovered branch line
                    +covered line
                    +covered line
                    diff --git a/README.md b/README.md
                    index 0000000..1111111 100644
                    --- a/README.md
                    +++ b/README.md
                    @@ -0,0 +1,1 @@
                    +docs
                    """),
                MinPatchBranchPercent: 75));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        var markdown = CoverageGateReportWriter.RenderMarkdown(result);
        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);

        Assert.True(result.Passed);
        Assert.Equal(result.LineCoverage.Percent, result.PatchLineCoverage?.Percent);
        Assert.Equal(result.BranchCoverage.Percent, result.PatchBranchCoverage?.Percent);
        Assert.Equal(5, result.PatchLineCoverage?.ChangedLines);
        Assert.Equal(4, result.PatchLineCoverage?.MeasurableLines);
        Assert.Equal(3, result.PatchLineCoverage?.CoveredLines);
        Assert.Equal(4, result.PatchBranchCoverage?.MeasurableBranches);
        Assert.Equal(3, result.PatchBranchCoverage?.CoveredBranches);
        Assert.Contains("| Patch lines | 75.00% (3/4 measurable, 5 changed) | 74.5% | pass |", markdown, StringComparison.Ordinal);
        Assert.Contains("| Patch branches | 75.00% (3/4 measurable, 5 changed) | 74.5% | pass |", markdown, StringComparison.Ordinal);

        var json = File.ReadAllText(Path.Join(temp.Path, "coverage-gate.json"));
        Assert.Contains("\"patchLine\": 75", json, StringComparison.Ordinal);
        Assert.Contains("\"patchBranch\": 75", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_FailsGate_WhenPatchBranchCoverageIsBelowThreshold()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="10" lines-valid="10" branches-covered="10" branches-valid="10">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="1" hits="1" branch="true" condition-coverage="50% (1/2)" />
                        <line number="2" hits="1" branch="true" condition-coverage="0% (0/2)" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            100,
            100,
            false,
            null,
            new CoveragePatchRequest(
                temp.Path,
                "origin/main",
                100,
                _ => Task.FromResult("""
                    diff --git a/src/Foo.cs b/src/Foo.cs
                    index 0000000..1111111 100644
                    --- a/src/Foo.cs
                    +++ b/src/Foo.cs
                    @@ -0,0 +1,2 @@
                    +covered line with partial branch
                    +covered line with uncovered branches
                    """),
                MinPatchBranchPercent: 50));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        var markdown = CoverageGateReportWriter.RenderMarkdown(result);

        Assert.False(result.Passed);
        Assert.Equal(100, result.PatchLineCoverage?.Percent);
        Assert.Equal(25, result.PatchBranchCoverage?.Percent);
        Assert.Contains("| Patch lines | 100.00% (2/2 measurable, 2 changed) | 99.5% | pass |", markdown, StringComparison.Ordinal);
        Assert.Contains("| Patch branches | 25.00% (1/4 measurable, 2 changed) | 49.5% | fail |", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_MergesDuplicateCoberturaLines_ForPatchLineAndBranchCoverage()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="3" lines-valid="4" branches-covered="6" branches-valid="8">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="7" hits="0" />
                        <line number="8" hits="1" branch="true" condition-coverage="100% (2/2)" />
                        <line number="9" hits="0" />
                        <line number="10" hits="0" branch="true" condition-coverage="50% (1/2)" />
                      </lines>
                    </class>
                    <class name="Example.Foo.Partial" filename="src/Foo.cs">
                      <lines>
                        <line number="7" hits="1" branch="true" condition-coverage="50% (1/2)" />
                        <line number="8" hits="0" />
                        <line number="9" hits="0" />
                        <line number="10" hits="1" branch="true" condition-coverage="100% (2/2)" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            75,
            75,
            false,
            null,
            new CoveragePatchRequest(
                temp.Path,
                "origin/main",
                75,
                _ => Task.FromResult("""
                    diff --git a/src/Foo.cs b/src/Foo.cs
                    index 0000000..1111111 100644
                    --- a/src/Foo.cs
                    +++ b/src/Foo.cs
                    @@ -0,0 +7,4 @@
                    +line seven
                    +line eight
                    +line nine
                    +line ten
                    """),
                MinPatchBranchPercent: 75));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.True(result.Passed);
        Assert.Equal(4, result.PatchLineCoverage?.MeasurableLines);
        Assert.Equal(3, result.PatchLineCoverage?.CoveredLines);
        Assert.Equal(75, result.PatchLineCoverage?.Percent);
        Assert.Equal(8, result.PatchBranchCoverage?.MeasurableBranches);
        Assert.Equal(6, result.PatchBranchCoverage?.CoveredBranches);
        Assert.Equal(75, result.PatchBranchCoverage?.Percent);
    }

    [Fact]
    public async Task EvaluateAsync_RejectsMalformedLineConditionCoverage_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="1" hits="1" branch="true" condition-coverage="100% (2)" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            0,
            0,
            false,
            null,
            new CoveragePatchRequest(
                temp.Path,
                "origin/main",
                null,
                _ => Task.FromResult("""
                    diff --git a/src/Foo.cs b/src/Foo.cs
                    index 0000000..1111111 100644
                    --- a/src/Foo.cs
                    +++ b/src/Foo.cs
                    @@ -0,0 +1,1 @@
                    +changed
                    """)));

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None));

        Assert.Contains("ASCOV006", exception.Message, StringComparison.Ordinal);
        Assert.Contains("condition coverage", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_FailsGate_WhenPatchLineCoverageIsBelowThreshold()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="100" lines-valid="100" branches-covered="10" branches-valid="10">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="1" hits="1" />
                        <line number="2" hits="0" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            95,
            85,
            false,
            null,
            new CoveragePatchRequest(temp.Path, "origin/main", 75, _ => Task.FromResult("""
                diff --git a/src/Foo.cs b/src/Foo.cs
                index 0000000..1111111 100644
                --- a/src/Foo.cs
                +++ b/src/Foo.cs
                @@ -0,0 +1,2 @@
                +covered
                +uncovered
                """)));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        var markdown = CoverageGateReportWriter.RenderMarkdown(result);

        Assert.False(result.Passed);
        Assert.Equal(50, result.PatchLineCoverage?.Percent);
        Assert.Contains("| Patch lines | 50.00% (1/2 measurable, 2 changed) | 74.5% | fail |", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_PassesPatchGate_WhenDiffHasNoMeasurableChangedLines()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="100" lines-valid="100" branches-covered="10" branches-valid="10" />
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            95,
            85,
            false,
            null,
            new CoveragePatchRequest(temp.Path, "origin/main", 95, _ => Task.FromResult("""
                diff --git a/README.md b/README.md
                index 0000000..1111111 100644
                --- a/README.md
                +++ b/README.md
                @@ -1,0 +1,2 @@
                +docs
                +more docs
                """)));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        var markdown = CoverageGateReportWriter.RenderMarkdown(result);

        Assert.True(result.Passed);
        Assert.Equal(100, result.PatchLineCoverage?.Percent);
        Assert.Equal(0, result.PatchLineCoverage?.MeasurableLines);
        Assert.Contains(
            "| Patch lines | 100.00% (no measurable changed lines, 2 changed) | 94.5% | pass |",
            markdown,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_ReportsPatchCoverage_WhenNoPatchThresholdIsConfigured()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="100" lines-valid="100" branches-covered="10" branches-valid="10">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="1" hits="1" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            95,
            85,
            false,
            null,
            new CoveragePatchRequest(temp.Path, "origin/main", null, _ => Task.FromResult("""
                diff --git a/src/Foo.cs b/src/Foo.cs
                index 0000000..1111111 100644
                --- a/src/Foo.cs
                +++ b/src/Foo.cs
                @@ -0,0 +1,1 @@
                +covered
                """)));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);
        var markdown = CoverageGateReportWriter.RenderMarkdown(result);

        Assert.True(result.Passed);
        Assert.Null(result.MinPatchLinePercent);
        Assert.Contains("| Patch lines | 100.00% (1/1 measurable, 1 changed) | report | reported |", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_NormalizesAbsoluteCoveragePathsUnderRepositoryRoot()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var sourceDirectory = Path.Join(temp.Path, "src");
        Directory.CreateDirectory(sourceDirectory);
        var sourceFile = Path.Join(sourceDirectory, "Foo.cs");
        var coverage = temp.WriteCoverage($$"""
            <coverage lines-covered="100" lines-valid="100" branches-covered="10" branches-valid="10">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="{{sourceFile}}">
                      <lines>
                        <line number="3" hits="1" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            95,
            85,
            false,
            null,
            new CoveragePatchRequest(temp.Path, "origin/main", 100, _ => Task.FromResult("""
                diff --git a/src/Foo.cs b/src/Foo.cs
                index 0000000..1111111 100644
                --- a/src/Foo.cs
                +++ b/src/Foo.cs
                @@ -0,0 +3,1 @@
                +covered
                """)));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.True(result.Passed);
        Assert.Equal(1, result.PatchLineCoverage?.MeasurableLines);
        Assert.Equal(1, result.PatchLineCoverage?.CoveredLines);
    }

    [Fact]
    public async Task EvaluateAsync_IgnoresAbsoluteCoveragePathsOutsideRepositoryRoot()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-repo-");
        using var outside = TempDirectory.Create("appsurface-coverage-outside-");
        var sourceFile = Path.Join(outside.Path, "Foo.cs");
        var coverage = repo.WriteCoverage($$"""
            <coverage lines-covered="100" lines-valid="100" branches-covered="10" branches-valid="10">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="{{sourceFile}}">
                      <lines>
                        <line number="3" hits="1" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoverageGateRequest(
            coverage,
            repo.Path,
            95,
            85,
            false,
            null,
            new CoveragePatchRequest(repo.Path, "origin/main", 100, _ => Task.FromResult("""
                diff --git a/src/Foo.cs b/src/Foo.cs
                index 0000000..1111111 100644
                --- a/src/Foo.cs
                +++ b/src/Foo.cs
                @@ -0,0 +3,1 @@
                +covered
                """)));

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.True(result.Passed);
        Assert.Equal(0, result.PatchLineCoverage?.MeasurableLines);
    }

    [Fact]
    public void ParseChangedLines_TracksContextLinesAndIgnoresDeletedFiles()
    {
        var changedLines = PatchCoverageEvaluator.ParseChangedLines("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 0000000..1111111 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -10,3 +10,4 @@
             existing
            -removed
            +added after context
             existing again
            +added after second context
            diff --git a/src/Deleted.cs b/src/Deleted.cs
            deleted file mode 100644
            --- a/src/Deleted.cs
            +++ /dev/null
            @@ -1,2 +0,0 @@
            -removed
            -removed
            """);

        Assert.True(changedLines.TryGetValue("src/Foo.cs", out var fooLines));
        Assert.Contains(11, fooLines);
        Assert.Contains(13, fooLines);
        Assert.DoesNotContain("src/Deleted.cs", changedLines.Keys);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsPatchThresholdWithoutDiffSource_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 0,
            MinBranch = 0,
            MinPatchLine = 85,
            MinPatchBranch = 85,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV011", exception.Message, StringComparison.Ordinal);
        Assert.Contains("patch diff source", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesPatchCoverageFromDiffFile_WithProvenance()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="1" hits="1" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var diffFile = Path.Join(temp.Path, "pr.diff");
        File.WriteAllText(diffFile, """
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 0000000..1111111 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            RepositoryRoot = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffFile = diffFile,
            DiffLabel = "pull|123`label\u0001",
            MinPatchLine = 100,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        var output = console.ReadOutputString();
        var markdown = File.ReadAllText(Path.Join(temp.Path, "coverage-gate.md"));
        var json = File.ReadAllText(Path.Join(temp.Path, "coverage-gate.json"));
        var targets = File.ReadAllText(Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsJson));
        Assert.Contains("patch lines 100.00% >= 99.5%", output, StringComparison.Ordinal);
        Assert.Contains("Patch targets:", output, StringComparison.Ordinal);
        Assert.Contains("Patch source: file", markdown, StringComparison.Ordinal);
        Assert.Contains("Patch label: pull\\|123\\`label", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain('\u0001', markdown);
        Assert.Contains("\"patchDiffSource\"", json, StringComparison.Ordinal);
        Assert.Contains("\"kind\": \"file\"", json, StringComparison.Ordinal);
        Assert.Contains("\"label\": \"pull|123`label\"", json, StringComparison.Ordinal);
        Assert.Contains("\"diffBase\": null", json, StringComparison.Ordinal);
        Assert.Contains("\"empty\": false", json, StringComparison.Ordinal);
        Assert.Contains("\"schemaVersion\": 1", targets, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsMarkdown)));
    }

    [Fact]
    public void RenderMarkdown_RendersUnknownPatchSourceKind()
    {
        var result = new CoverageGateResult(
            "coverage.cobertura.xml",
            new CoverageMetric(1, 1, 100),
            new CoverageMetric(1, 1, 100),
            100,
            100,
            true,
            "coverage-gate.json",
            "coverage-gate.md",
            PatchDiffSource: new PatchDiffSourceReport(
                (PatchDiffSourceKind)999,
                "future source",
                null,
                null,
                0,
                "sha",
                true,
                true));

        var markdown = CoverageGateReportWriter.RenderMarkdown(result);

        Assert.Contains("Patch source: 999", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsPatchCoverageFromStdinProvider()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="7" hits="1" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            RepositoryRoot = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffStdin = true,
            DiffLabel = "stdin diff",
            MinPatchLine = 100,
            NoGithubSummary = true,
            StdinTextProvider = _ => Task.FromResult("""
                diff --git a/src/Foo.cs b/src/Foo.cs
                index 0000000..1111111 100644
                --- a/src/Foo.cs
                +++ b/src/Foo.cs
                @@ -0,0 +7,1 @@
                +covered
                """)
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        var json = File.ReadAllText(Path.Join(temp.Path, "coverage-gate.json"));
        var targets = File.ReadAllText(Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsJson));
        Assert.Contains("\"kind\": \"stdin\"", json, StringComparison.Ordinal);
        Assert.Contains("\"label\": \"stdin diff\"", json, StringComparison.Ordinal);
        Assert.Contains("\"diffBase\": null", json, StringComparison.Ordinal);
        Assert.Contains("\"kind\": \"stdin\"", targets, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsMarkdown)));
    }

    [Fact]
    public async Task ExecuteAsync_ReadsPatchCoverageFromRedirectedStdin()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="9" hits="1" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var originalInput = System.Console.In;
        using var redirectedInput = new StringReader("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 0000000..1111111 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +9,1 @@
            +covered
            """);
        System.Console.SetIn(redirectedInput);
        try
        {
            var command = new CoverageGateCommand
            {
                CoveragePath = coverage,
                OutputDirectory = temp.Path,
                RepositoryRoot = temp.Path,
                MinLine = 100,
                MinBranch = 100,
                DiffStdin = true,
                MinPatchLine = 100,
                NoGithubSummary = true,
                IsInputRedirectedProvider = () => true
            };
            using var console = new FakeInMemoryConsole();

            await command.ExecuteAsync(console, CancellationToken.None);

            var output = console.ReadOutputString();
            var json = File.ReadAllText(Path.Join(temp.Path, "coverage-gate.json"));
            Assert.Contains("patch lines 100.00% >= 99.5%", output, StringComparison.Ordinal);
            Assert.Contains("\"kind\": \"stdin\"", json, StringComparison.Ordinal);
            Assert.Contains("\"sha256\"", json, StringComparison.Ordinal);
        }
        finally
        {
            System.Console.SetIn(originalInput);
        }
    }

    [Fact]
    public async Task ExecuteAsync_AcceptsEmptyExternalDiff_AsEmptyPatch()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var diffFile = Path.Join(temp.Path, "empty.diff");
        File.WriteAllText(diffFile, string.Empty);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            RepositoryRoot = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffFile = diffFile,
            MinPatchLine = 100,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        var markdown = File.ReadAllText(Path.Join(temp.Path, "coverage-gate.md"));
        var json = File.ReadAllText(Path.Join(temp.Path, "coverage-gate.json"));
        var targets = File.ReadAllText(Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsJson));
        Assert.Contains("no measurable changed lines, 0 changed", markdown, StringComparison.Ordinal);
        Assert.Contains("\"empty\": true", json, StringComparison.Ordinal);
        Assert.Contains("\"targets\": []", targets, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Join(temp.Path, CoverageGateArtifactNames.PatchTargetsMarkdown)));
    }

    [Fact]
    public async Task ExecuteAsync_RejectsMalformedExternalDiff_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var diffFile = Path.Join(temp.Path, "error.diff");
        File.WriteAllText(diffFile, """{"message":"bad credentials"}""");
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            RepositoryRoot = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffFile = diffFile,
            MinPatchLine = 100,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV015", exception.Message, StringComparison.Ordinal);
        Assert.Contains("unified diff", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsMalformedStdinDiff_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            RepositoryRoot = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffStdin = true,
            MinPatchLine = 100,
            NoGithubSummary = true,
            StdinTextProvider = _ => Task.FromResult("<html>login required</html>")
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV015", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--diff-stdin", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsTruncatedExternalDiff_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var diffFile = Path.Join(temp.Path, "truncated.diff");
        File.WriteAllText(diffFile, """
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            RepositoryRoot = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffFile = diffFile,
            MinPatchLine = 100,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV015", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsMissingDiffFile_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            RepositoryRoot = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffFile = Path.Join(temp.Path, "missing.diff"),
            MinPatchLine = 100,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV013", exception.Message, StringComparison.Ordinal);
        Assert.Contains("was not found", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsDirectoryDiffFile_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            RepositoryRoot = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffFile = temp.Path,
            MinPatchLine = 100,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV013", exception.Message, StringComparison.Ordinal);
        Assert.Contains("not a directory", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PatchCoverageEvaluator_EvaluateAsync_UsesDiffTextOverload()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="4" hits="1" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        var request = new CoveragePatchRequest(temp.Path, "origin/main", 100);

        var result = await PatchCoverageEvaluator.EvaluateAsync(
            coverage,
            request,
            """
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 0000000..1111111 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +4,1 @@
            +covered
            """,
            CancellationToken.None);

        Assert.Equal("origin/main", result.LineCoverage.DiffBase);
        Assert.Equal(1, result.LineCoverage.CoveredLines);
        Assert.Equal(100, result.LineCoverage.Percent);
    }

    [Fact]
    public async Task PatchDiffSource_ForFile_RejectsDirectory_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var source = PatchDiffSource.ForFile(temp.Path, "directory", 1024);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => source.ReadAsync(temp.Path, CancellationToken.None));

        Assert.Contains("ASCOV013", exception.Message, StringComparison.Ordinal);
        Assert.Contains("not a directory", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PatchDiffSource_ForSnapshot_ShouldPreserveCapturedBytesAndVerifyTheDigest()
    {
        var bytes = Encoding.UTF8.GetBytes("--- a/src/Original.cs\n+++ b/src/Original.cs\n");
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        var source = PatchDiffSource.ForSnapshot(bytes, "change.diff", 1024, sha256);
        bytes[0] = (byte)'X';

        var artifact = await source.ReadAsync(Directory.GetCurrentDirectory(), CancellationToken.None);

        Assert.Contains("--- a/src/Original.cs", artifact.Text, StringComparison.Ordinal);
        var invalidSource = PatchDiffSource.ForSnapshot(Encoding.UTF8.GetBytes("--- a/a.cs\n+++ b/a.cs\n"), "change.diff", 1024, new string('0', 64));
        var exception = await Assert.ThrowsAsync<CommandException>(() => invalidSource.ReadAsync(Directory.GetCurrentDirectory(), CancellationToken.None));
        Assert.Contains("ASCOV013", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PatchDiffSource_ForFile_RejectsOversizedFile_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var path = Path.Join(temp.Path, "too-large.diff");
        File.WriteAllText(path, "0123456789");
        var source = PatchDiffSource.ForFile(path, "too large", maxBytes: 4);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => source.ReadAsync(temp.Path, CancellationToken.None));

        Assert.Contains("ASCOV013", exception.Message, StringComparison.Ordinal);
        Assert.Contains("too large", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PatchDiffSource_ForFile_RejectsUnreadableFile_WithDiagnostic()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var path = Path.Join(temp.Path, "unreadable.diff");
        File.WriteAllText(path, "diff --git a/file b/file");
        File.SetUnixFileMode(path, UnixFileMode.None);
        var source = PatchDiffSource.ForFile(path, "unreadable", maxBytes: 1024);

        try
        {
            var exception = await Assert.ThrowsAsync<CommandException>(
                () => source.ReadAsync(temp.Path, CancellationToken.None));

            Assert.Contains("ASCOV013", exception.Message, StringComparison.Ordinal);
            Assert.Contains("Failed to read", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task PatchDiffSource_ForStdin_RejectsOversizedProviderText_WithDiagnostic()
    {
        var source = PatchDiffSource.ForStdin(
            "stdin",
            maxBytes: 4,
            _ => Task.FromResult("0123456789"));

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => source.ReadAsync(Directory.GetCurrentDirectory(), CancellationToken.None));

        Assert.Contains("ASCOV013", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--diff-stdin", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PatchDiffSource_ForGitBase_ReadsEmptyDiff_WhenBaseIsCurrentHead()
    {
        var repositoryRoot = GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory);
        var source = PatchDiffSource.ForGitBase("HEAD", "current");

        var artifact = await source.ReadAsync(repositoryRoot, CancellationToken.None);

        Assert.Equal(PatchDiffSourceKind.GitBase, source.Kind);
        Assert.Empty(artifact.Text);
        Assert.True(artifact.Empty);
    }

    [Fact]
    public async Task PatchDiffSource_ForGitBase_UsesConfiguredDiffProvider()
    {
        const string diff = "diff --git a/README.md b/README.md\n";
        var source = PatchDiffSource.ForGitBase("HEAD~1", "previous", _ => Task.FromResult(diff));

        var artifact = await source.ReadAsync(Directory.GetCurrentDirectory(), CancellationToken.None);

        Assert.Equal(PatchDiffSourceKind.GitBase, source.Kind);
        Assert.Equal(diff, artifact.Text);
        Assert.False(artifact.Empty);
    }

    [Fact]
    public async Task PatchCoverageEvaluator_RejectsMalformedExternalGitSource_WithDiffBaseDisplay()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var source = new PatchDiffSource(
            PatchDiffSourceKind.GitBase,
            "git artifact",
            "origin/main",
            null,
            true,
            (_, _) => Task.FromResult(PatchDiffArtifact.FromText("not a diff")));
        var request = new CoveragePatchRequest(temp.Path, source, 100);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => PatchCoverageEvaluator.EvaluateAsync(coverage, request, CancellationToken.None));

        Assert.Contains("ASCOV015", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--diff-base 'origin/main'", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"a/\\..\\Unrepresentable.cs", @"b/\\..\\Unrepresentable.cs")]
    [InlineData(@"a/\\Leading.cs", @"b/\\Leading.cs")]
    [InlineData(@"a/Prefix\\Interior.cs", @"b/Prefix\\Interior.cs")]
    public async Task CoverageGateEvaluator_RejectsGitPathsWithLiteralBackslash_WithDiagnostic(
        string oldDiffPath,
        string newDiffPath)
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-malformed-git-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1">
              <packages><package name="Example"><classes>
                <class name="Example.Z" filename="src/Z.cs"><lines>
                  <line number="1" hits="0" />
                </lines></class>
              </classes></package></packages>
            </coverage>
            """);
        var diff = $$"""
            diff --git "{{oldDiffPath}}" "{{newDiffPath}}"
            index 0000000..1111111 100644
            --- "{{oldDiffPath}}"
            +++ "{{newDiffPath}}"
            @@ -0,0 +1,1 @@
            +unrepresentable
            diff --git a/src/Z.cs b/src/Z.cs
            index 0000000..1111111 100644
            --- a/src/Z.cs
            +++ b/src/Z.cs
            @@ -0,0 +1,1 @@
            +uncovered
            """;
        var parsed = PatchCoverageEvaluator.ParseChangedLinesDetailed(diff);
        Assert.Equal(PatchDiffParseStatus.Malformed, parsed.Status);
        Assert.Empty(parsed.ChangedLines);
        Assert.DoesNotContain("src/Z.cs", parsed.ChangedLines.Keys);

        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            0,
            0,
            false,
            null,
            new CoveragePatchRequest(temp.Path, "origin/main", 100, _ => Task.FromResult(diff)));

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None));

        Assert.Contains("ASCOV015", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--diff-base 'origin/main'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("path that cannot be represented safely", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsMultipleDiffSources_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var diffFile = Path.Join(temp.Path, "pr.diff");
        File.WriteAllText(diffFile, string.Empty);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffBase = "origin/main",
            DiffFile = diffFile,
            MinPatchLine = 100,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV012", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsDiffLabelWithoutSource_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffLabel = "orphan",
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV016", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsDiffLabelThatIsTooLong_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffStdin = true,
            DiffLabel = new string('a', 201),
            MinPatchLine = 100,
            NoGithubSummary = true,
            StdinTextProvider = _ => Task.FromResult(string.Empty)
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV016", exception.Message, StringComparison.Ordinal);
        Assert.Contains("display characters", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsInteractiveDiffStdin_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffStdin = true,
            MinPatchLine = 100,
            NoGithubSummary = true,
            IsInputRedirectedProvider = () => false
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV014", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsTooLargeStdinProvider_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            RepositoryRoot = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffStdin = true,
            MinPatchLine = 100,
            NoGithubSummary = true,
            ExternalDiffSizeLimitBytes = 4,
            StdinTextProvider = _ => Task.FromResult("too large")
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV013", exception.Message, StringComparison.Ordinal);
        Assert.Contains("too large", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsTooLargeDiffFile_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var diffFile = Path.Join(temp.Path, "too-large.diff");
        File.WriteAllText(diffFile, """
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            RepositoryRoot = temp.Path,
            MinLine = 100,
            MinBranch = 100,
            DiffFile = diffFile,
            MinPatchLine = 100,
            NoGithubSummary = true,
            ExternalDiffSizeLimitBytes = 4
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV013", exception.Message, StringComparison.Ordinal);
        Assert.Contains("too large", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateArtifactFromBoundedBytes_RejectsBytesThatExceedLimitAfterRead()
    {
        var exception = Assert.Throws<CommandException>(
            () => PatchDiffSource.CreateArtifactFromBoundedBytes(
                Encoding.UTF8.GetBytes("too large"),
                4,
                "--diff-file is too large. Limit is 4 bytes: /tmp/pr.diff"));

        Assert.Contains("ASCOV013", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--diff-file is too large", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsTooLargeRedirectedStdin_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var originalInput = System.Console.In;
        using var redirectedInput = new StringReader("too large");
        System.Console.SetIn(redirectedInput);
        try
        {
            var command = new CoverageGateCommand
            {
                CoveragePath = coverage,
                OutputDirectory = temp.Path,
                RepositoryRoot = temp.Path,
                MinLine = 100,
                MinBranch = 100,
                DiffStdin = true,
                MinPatchLine = 100,
                NoGithubSummary = true,
                ExternalDiffSizeLimitBytes = 4,
                IsInputRedirectedProvider = () => true
            };
            using var console = new FakeInMemoryConsole();

            var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
                async () => await command.ExecuteAsync(console, CancellationToken.None));

            Assert.Contains("ASCOV013", exception.Message, StringComparison.Ordinal);
            Assert.Contains("too large", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            System.Console.SetIn(originalInput);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsInvalidRepositoryRoot_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var diffFile = Path.Join(temp.Path, "empty.diff");
        File.WriteAllText(diffFile, string.Empty);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            RepositoryRoot = Path.Join(temp.Path, "missing"),
            MinLine = 100,
            MinBranch = 100,
            DiffFile = diffFile,
            MinPatchLine = 100,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV016", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseChangedLinesDetailed_CoversActiveHunkBodyBranches()
    {
        var validActiveBody = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -10,2 +10,3 @@
            -old
            +new
             context
            +extra
            """);
        var validNoNewlineMarkerWhileActive = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,2 +1,2 @@
            -old
            \ No newline at end of file
            +new
             context
            """);
        var tooManyDeletedLines = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,0 +1,2 @@
            -unexpected
            """);
        var tooManyAddedLines = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,1 +1,0 @@
            +unexpected
            """);
        var tooManyContextLines = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,0 +1,1 @@
             unexpected
            """);
        var missingTargetFile = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            deleted file mode 100644
            --- a/src/Foo.cs
            +++ /dev/null
            @@ -1,1 +0,1 @@
             unexpected
            """);
        var junkInActiveHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,1 +1,1 @@
            junk
            """);

        Assert.Equal(PatchDiffParseStatus.ValidWithAddedLines, validActiveBody.Status);
        Assert.Contains(10, validActiveBody.ChangedLines["src/Foo.cs"]);
        Assert.Contains(12, validActiveBody.ChangedLines["src/Foo.cs"]);
        Assert.Equal(PatchDiffParseStatus.ValidWithAddedLines, validNoNewlineMarkerWhileActive.Status);
        Assert.Contains(1, validNoNewlineMarkerWhileActive.ChangedLines["src/Foo.cs"]);
        Assert.Equal(PatchDiffParseStatus.Malformed, tooManyDeletedLines.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, tooManyAddedLines.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, tooManyContextLines.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, missingTargetFile.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, junkInActiveHunk.Status);
    }

    [Fact]
    public void ParseChangedLinesDetailed_CoversCompletedHunkMalformedBranches()
    {
        var extraDeletedLine = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,1 +1,1 @@
            -old
            +new
            -extra
            """);
        var extraAddedLine = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,1 +1,1 @@
            -old
            +new
            +extra
            """);
        var extraContextLine = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,1 +1,1 @@
            -old
            +new
             extra
            """);
        var emptyLineBeforeDiff = PatchCoverageEvaluator.ParseChangedLinesDetailed("""

            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +new
            """);
        var nextDiffStartsBeforeHunkComplete = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,2 @@
            +new
            diff --git a/src/Other.cs b/src/Other.cs
            """);

        Assert.Equal(PatchDiffParseStatus.Malformed, extraDeletedLine.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, extraAddedLine.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, extraContextLine.Status);
        Assert.Equal(PatchDiffParseStatus.ValidWithAddedLines, emptyLineBeforeDiff.Status);
        Assert.Contains(1, emptyLineBeforeDiff.ChangedLines["src/Foo.cs"]);
        Assert.Equal(PatchDiffParseStatus.Malformed, nextDiffStartsBeforeHunkComplete.Status);
    }

    [Theory]
    [InlineData("old mode 100644")]
    [InlineData("new mode 100755")]
    [InlineData("rename from src/Old.cs")]
    [InlineData("rename to src/New.cs")]
    [InlineData("copy from src/Old.cs")]
    [InlineData("copy to src/New.cs")]
    [InlineData("similarity index 100%")]
    [InlineData("dissimilarity index 100%")]
    [InlineData("new file mode 100644")]
    [InlineData("deleted file mode 100644")]
    [InlineData("index 1111111..2222222 100644")]
    public void ParseChangedLinesDetailed_RejectsMetadataAfterPatchBody(string metadataLine)
    {
        var result = PatchCoverageEvaluator.ParseChangedLinesDetailed($"""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            {metadataLine}
            """);

        Assert.Equal(PatchDiffParseStatus.Malformed, result.Status);
    }

    [Fact]
    public void ParseChangedLinesDetailed_CoversParserStateEdgeBranches()
    {
        var oldFileMarkerAfterIncompleteHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,2 @@
            +covered
            --- a/src/Other.cs
            """);
        var noNewlineMarkerOutsideHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            \ No newline at end of file
            """);
        var binaryPatchWithBlankSeparator = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/assets/image.bin b/assets/image.bin
            index 1111111..2222222 100644
            GIT binary patch

            literal 0
            HcmV?d00001
            """);
        var oldModeOnly = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            old mode 100644
            """);
        var renameFromOnly = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Old.cs b/src/New.cs
            similarity index 100%
            rename from src/Old.cs
            """);
        var copyFromOnly = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Old.cs b/src/New.cs
            similarity index 100%
            copy from src/Old.cs
            """);

        Assert.Equal(PatchDiffParseStatus.Malformed, oldFileMarkerAfterIncompleteHunk.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, noNewlineMarkerOutsideHunk.Status);
        Assert.Equal(PatchDiffParseStatus.ValidNoAddedLines, binaryPatchWithBlankSeparator.Status);
        Assert.Empty(binaryPatchWithBlankSeparator.ChangedLines);
        Assert.Equal(PatchDiffParseStatus.Malformed, oldModeOnly.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, renameFromOnly.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, copyFromOnly.Status);
    }

    [Fact]
    public void ParseChangedLinesDetailed_ClassifiesValidNoAddedLineAndMalformedDiffs()
    {
        var deletedOnly = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Deleted.cs b/src/Deleted.cs
            deleted file mode 100644
            --- a/src/Deleted.cs
            +++ /dev/null
            @@ -1,1 +0,0 @@
            -removed
            """);
        var modeOnly = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/ModeOnly.cs b/src/ModeOnly.cs
            old mode 100644
            new mode 100755
            """);
        var renameOnly = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Old.cs b/src/New.cs
            similarity index 100%
            rename from src/Old.cs
            rename to src/New.cs
            """);
        var copyOnly = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Old.cs b/src/New.cs
            similarity index 100%
            copy from src/Old.cs
            copy to src/New.cs
            """);
        var emptyFileAdded = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Empty.cs b/src/Empty.cs
            new file mode 100644
            index 0000000..e69de29
            """);
        var emptyFileDeleted = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Empty.cs b/src/Empty.cs
            deleted file mode 100644
            index e69de29..0000000
            """);
        var binaryFilesDiffer = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/assets/image.bin b/assets/image.bin
            index 1111111..2222222 100644
            Binary files a/assets/image.bin and b/assets/image.bin differ
            """);
        var gitBinaryPatch = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/assets/image.bin b/assets/image.bin
            index 1111111..2222222 100644
            GIT binary patch
            literal 0
            HcmV?d00001
            """);
        var noNewlineMarker = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            index 1111111..2222222 100644
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,1 +1,1 @@
            -old
            +changed
            \ No newline at end of file
            """);
        var markerLikeHunkContent = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Markers.cs b/src/Markers.cs
            index 1111111..2222222 100644
            --- a/src/Markers.cs
            +++ b/src/Markers.cs
            @@ -1,1 +1,1 @@
            --- old heading
            +++ new heading
            """);
        var plainUnifiedMultiFile = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +foo
            --- a/src/Bar.cs
            +++ b/src/Bar.cs
            @@ -0,0 +3,1 @@
            +bar
            """);
        var junkBeforeDiff = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            warning: not part of the diff
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            """);
        var junkAfterHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            not part of the diff
            """);
        var metadataAfterHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            index 1111111..2222222
            """);
        var fileMarkerAfterHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            --- a/src/Other.cs
            """);
        var newFileMarkerAfterHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            +++ b/src/Other.cs
            """);
        var binaryMarkerAfterHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            Binary files a/assets/image.bin and b/assets/image.bin differ
            """);
        var gitBinaryPatchAfterHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            GIT binary patch
            """);
        var fileMarkerAfterIncompleteBinaryPatch = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/assets/image.bin b/assets/image.bin
            index 1111111..2222222 100644
            GIT binary patch
            --- a/src/Other.cs
            """);
        var bogusNoNewlineMarker = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            \ arbitrary junk
            """);
        var noNewlineMarkerBeforeBody = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,1 +1,1 @@
            \ No newline at end of file
            -old
            +covered
            """);
        var duplicateNoNewlineMarker = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,1 +1,1 @@
            -old
            \ No newline at end of file
            \ No newline at end of file
            +covered
            """);
        var loneNewFileMarkerWithHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            """);
        var loneOldFileMarkerWithHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            --- a/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            """);
        var duplicateOldFileMarker = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            --- a/src/Foo.cs
            --- a/src/Other.cs
            +++ b/src/Foo.cs
            @@ -0,0 +1,1 @@
            +covered
            """);
        var duplicateNewFileMarker = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            +++ b/src/Other.cs
            @@ -0,0 +1,1 @@
            +covered
            """);
        var truncatedEmptyFileAdded = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Empty.cs b/src/Empty.cs
            new file mode 100644
            """);
        var truncatedEmptyFileDeleted = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Empty.cs b/src/Empty.cs
            deleted file mode 100644
            """);
        var truncatedNonEmptyFileAdded = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/NotEmpty.cs b/src/NotEmpty.cs
            new file mode 100644
            index 0000000..1111111
            """);
        var truncatedNonEmptyFileDeleted = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/NotEmpty.cs b/src/NotEmpty.cs
            deleted file mode 100644
            index 1111111..0000000
            """);
        var truncatedModeAndContent = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/ModeAndContent.cs b/src/ModeAndContent.cs
            old mode 100644
            new mode 100755
            index 1111111..2222222
            """);
        var truncatedRenameAndContent = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Old.cs b/src/New.cs
            similarity index 90%
            rename from src/Old.cs
            rename to src/New.cs
            index 1111111..2222222
            """);
        var truncatedCopyAndContent = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Old.cs b/src/New.cs
            similarity index 90%
            copy from src/Old.cs
            copy to src/New.cs
            index 1111111..2222222
            """);
        var truncatedGitBinaryPatch = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/assets/image.bin b/assets/image.bin
            index 1111111..2222222 100644
            GIT binary patch
            """);
        var truncatedGitBinaryPatchBody = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/assets/image.bin b/assets/image.bin
            index 1111111..2222222 100644
            GIT binary patch
            literal 4
            """);
        var malformedIndexWithoutRange = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Empty.cs b/src/Empty.cs
            new file mode 100644
            index malformed
            """);
        var malformed = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ not-a-hunk
            +covered
            """);
        var malformedOldRange = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -bad +1,1 @@
            +covered
            """);
        var malformedBlankNewRange = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,1 + @@
            +covered
            """);
        var malformedMissingPlusRange = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,1 1,1 @@
            +covered
            """);
        var malformedNewRange = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -1,1 +bad @@
            +covered
            """);
        var truncated = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            """);
        var truncatedHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -10,1 +10,1 @@
            """);
        var zeroLengthHunk = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -0,0 +0,0 @@
            """);
        var blankOnly = PatchCoverageEvaluator.ParseChangedLinesDetailed("""

            """);
        var newlineOnly = PatchCoverageEvaluator.ParseChangedLinesDetailed(Environment.NewLine);

        Assert.Equal(PatchDiffParseStatus.ValidNoAddedLines, deletedOnly.Status);
        Assert.Empty(deletedOnly.ChangedLines);
        Assert.Equal(PatchDiffParseStatus.ValidNoAddedLines, modeOnly.Status);
        Assert.Empty(modeOnly.ChangedLines);
        Assert.Equal(PatchDiffParseStatus.ValidNoAddedLines, renameOnly.Status);
        Assert.Empty(renameOnly.ChangedLines);
        Assert.Equal(PatchDiffParseStatus.ValidNoAddedLines, copyOnly.Status);
        Assert.Empty(copyOnly.ChangedLines);
        Assert.Equal(PatchDiffParseStatus.ValidNoAddedLines, emptyFileAdded.Status);
        Assert.Empty(emptyFileAdded.ChangedLines);
        Assert.Equal(PatchDiffParseStatus.ValidNoAddedLines, emptyFileDeleted.Status);
        Assert.Empty(emptyFileDeleted.ChangedLines);
        Assert.Equal(PatchDiffParseStatus.ValidNoAddedLines, binaryFilesDiffer.Status);
        Assert.Empty(binaryFilesDiffer.ChangedLines);
        Assert.Equal(PatchDiffParseStatus.ValidNoAddedLines, gitBinaryPatch.Status);
        Assert.Empty(gitBinaryPatch.ChangedLines);
        Assert.Equal(PatchDiffParseStatus.ValidWithAddedLines, noNewlineMarker.Status);
        Assert.Equal(PatchDiffParseStatus.ValidWithAddedLines, markerLikeHunkContent.Status);
        Assert.Contains(1, markerLikeHunkContent.ChangedLines["src/Markers.cs"]);
        Assert.Equal(PatchDiffParseStatus.ValidWithAddedLines, plainUnifiedMultiFile.Status);
        Assert.Contains(1, plainUnifiedMultiFile.ChangedLines["src/Foo.cs"]);
        Assert.Contains(3, plainUnifiedMultiFile.ChangedLines["src/Bar.cs"]);
        Assert.Equal(PatchDiffParseStatus.Malformed, junkBeforeDiff.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, junkAfterHunk.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, metadataAfterHunk.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, fileMarkerAfterHunk.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, newFileMarkerAfterHunk.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, binaryMarkerAfterHunk.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, gitBinaryPatchAfterHunk.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, fileMarkerAfterIncompleteBinaryPatch.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, bogusNoNewlineMarker.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, noNewlineMarkerBeforeBody.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, duplicateNoNewlineMarker.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, loneNewFileMarkerWithHunk.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, loneOldFileMarkerWithHunk.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, duplicateOldFileMarker.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, duplicateNewFileMarker.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, truncatedEmptyFileAdded.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, truncatedEmptyFileDeleted.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, truncatedNonEmptyFileAdded.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, truncatedNonEmptyFileDeleted.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, truncatedModeAndContent.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, truncatedRenameAndContent.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, truncatedCopyAndContent.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, truncatedGitBinaryPatch.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, truncatedGitBinaryPatchBody.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, malformedIndexWithoutRange.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, malformed.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, malformedOldRange.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, malformedBlankNewRange.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, malformedMissingPlusRange.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, malformedNewRange.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, truncated.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, truncatedHunk.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, zeroLengthHunk.Status);
        Assert.Equal(PatchDiffParseStatus.Empty, blankOnly.Status);
        Assert.Equal(PatchDiffParseStatus.Malformed, newlineOnly.Status);
    }

    [Theory]
    [InlineData("0000..e69d", true)]
    [InlineData("0000..e69de2", true)]
    [InlineData("0000000..e69de29", true)]
    [InlineData("e69de29..0000000", true)]
    [InlineData("0000..473a", true)]
    [InlineData("0000..473a0", true)]
    [InlineData("473a0f4..0000000", true)]
    [InlineData("000..e69d", false)]
    [InlineData("000..473a", false)]
    [InlineData("0000000..e69de29bb2d1d6434b8b29ae775ad8c2e48c53910", false)]
    [InlineData("0000000..473a0f4c3be8a93681a267e3b1e9a7dcda1185436fe141f7749120a3037218130", false)]
    [InlineData("0000000000000000000000000000000000000000000..e69de29", false)]
    [InlineData("00000000000000000000000000000000000000000000000000000000000000000..473a0f4", false)]
    [InlineData("0000000..aaaaaaaa", false)]
    [InlineData("0000000..1111111", false)]
    [InlineData("1111111..0000000", false)]
    public void ParseChangedLinesDetailed_RecognizesOnlyValidEmptyBlobIndexAbbreviations(
        string indexRange,
        bool isEmptyBlobIndex)
    {
        var result = PatchCoverageEvaluator.ParseChangedLinesDetailed($"""
            diff --git a/src/Empty.cs b/src/Empty.cs
            new file mode 100644
            index {indexRange}
            """);

        Assert.Equal(
            isEmptyBlobIndex ? PatchDiffParseStatus.ValidNoAddedLines : PatchDiffParseStatus.Malformed,
            result.Status);
        Assert.Empty(result.ChangedLines);
    }

    [Fact]
    public void ParseChangedLinesDetailed_RecognizesFullSha1AndSha256EmptyBlobIds()
    {
        const string emptyBlobSha1 = "e69de29bb2d1d6434b8b29ae775ad8c2e48c5391";
        const string emptyBlobSha256 = "473a0f4c3be8a93681a267e3b1e9a7dcda1185436fe141f7749120a303721813";

        var sha1 = PatchCoverageEvaluator.ParseChangedLinesDetailed($"""
            diff --git a/src/Empty.cs b/src/Empty.cs
            new file mode 100644
            index {new string('0', emptyBlobSha1.Length)}..{emptyBlobSha1}
            """);
        var sha256 = PatchCoverageEvaluator.ParseChangedLinesDetailed($"""
            diff --git a/src/Empty.cs b/src/Empty.cs
            new file mode 100644
            index {new string('0', emptyBlobSha256.Length)}..{emptyBlobSha256}
            """);

        Assert.Equal(PatchDiffParseStatus.ValidNoAddedLines, sha1.Status);
        Assert.Empty(sha1.ChangedLines);
        Assert.Equal(PatchDiffParseStatus.ValidNoAddedLines, sha256.Status);
        Assert.Empty(sha256.ChangedLines);
    }

    [Fact]
    public void ParseChangedLinesDetailed_ContinuesAfterSha256EmptyFileEntriesToCoveredHunk()
    {
        var result = PatchCoverageEvaluator.ParseChangedLinesDetailed("""
            diff --git a/src/EmptyAdded.cs b/src/EmptyAdded.cs
            new file mode 100644
            index 0000000..473a0f4c3be8a93681a267e3b1e9a7dcda1185436fe141f7749120a303721813
            diff --git a/src/EmptyDeleted.cs b/src/EmptyDeleted.cs
            deleted file mode 100644
            index 473a0f4..0000000
            diff --git a/src/Changed.cs b/src/Changed.cs
            index 1111111..2222222 100644
            --- a/src/Changed.cs
            +++ b/src/Changed.cs
            @@ -1,1 +1,2 @@
             existing
            +covered
            """);

        Assert.Equal(PatchDiffParseStatus.ValidWithAddedLines, result.Status);
        Assert.Single(result.ChangedLines);
        Assert.Contains(2, result.ChangedLines["src/Changed.cs"]);
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\\\outside\\\\Foo.cs")]
    [InlineData("./")]
    [InlineData("src/../Foo.cs")]
    [InlineData("src/./Foo.cs")]
    public void ParseChangedLinesDetailed_RejectsUnsafePaths(string path)
    {
        var result = PatchCoverageEvaluator.ParseChangedLinesDetailed($"""
            diff --git a/src/Foo.cs b/{path}
            index 0000000..1111111 100644
            --- a/src/Foo.cs
            +++ {path}
            @@ -0,0 +1,1 @@
            +unsafe
            """);

        Assert.Equal(PatchDiffParseStatus.Malformed, result.Status);
        Assert.Empty(result.ChangedLines);
    }

    [Fact]
    public async Task ReadDiffAsync_ThrowsDiagnostic_WhenRepositoryRootDoesNotExist()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var missingRepositoryRoot = Path.Join(temp.Path, "missing");

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => GitDiffReader.ReadDiffAsync(missingRepositoryRoot, "origin/main", CancellationToken.None));

        Assert.Contains("ASCOV010", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadDiffAsync_ThrowsDiagnostic_WhenGitDiffExitsNonZero()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => GitDiffReader.ReadDiffAsync(temp.Path, "origin/main", CancellationToken.None));

        Assert.Contains("ASCOV010", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Failed to read git diff", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadDiffAsync_ThrowsDiagnostic_WhenHeadParentIsUnavailable()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        File.WriteAllText(Path.Join(temp.Path, "README.md"), "one commit" + Environment.NewLine);
        await RunGitAsync(temp.Path, "init");
        await RunGitAsync(temp.Path, "config", "user.email", "tests@example.invalid");
        await RunGitAsync(temp.Path, "config", "user.name", "AppSurface Tests");
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "initial");

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => GitDiffReader.ReadDiffAsync(temp.Path, "HEAD^1", CancellationToken.None));

        Assert.Contains("ASCOV010", exception.Message, StringComparison.Ordinal);
        Assert.Contains("HEAD^1", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadDiffAsync_RejectsOptionLikeBaseWithoutWritingOutsideReports()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-git-options-");
        File.WriteAllText(Path.Join(temp.Path, "Sample.cs"), "public class Sample { }\n");
        await RunGitAsync(temp.Path, "init");
        await RunGitAsync(temp.Path, "config", "user.email", "tests@example.invalid");
        await RunGitAsync(temp.Path, "config", "user.name", "AppSurface Tests");
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "base");
        var destination = Path.Join(temp.Path, "unexpected-output");

        await Assert.ThrowsAsync<CommandException>(() => GitDiffReader.ReadDiffAsync(
            temp.Path, "--output=" + destination, CancellationToken.None));

        Assert.False(File.Exists(destination));
        Assert.False(File.Exists(destination + "...HEAD"));
    }

    [Fact]
    public async Task ReadDiffAsync_UsesCommittedTextWithoutRunningConfiguredTextConverter()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-git-textconv-");
        var sample = Path.Join(temp.Path, "Sample.cs");
        var marker = Path.Join(temp.Path, "converter-called");
        File.WriteAllText(Path.Join(temp.Path, ".gitattributes"), "*.cs diff=fixture\n");
        File.WriteAllText(sample, "// before\n");
        await RunGitAsync(temp.Path, "init");
        await RunGitAsync(temp.Path, "config", "user.email", "tests@example.invalid");
        await RunGitAsync(temp.Path, "config", "user.name", "AppSurface Tests");
        await RunGitAsync(temp.Path, "config", "diff.fixture.textconv", "echo invoked > converter-called #");
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "base");
        await File.WriteAllTextAsync(sample, "// after\n");
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "change");

        var diff = await GitDiffReader.ReadDiffAsync(temp.Path, "HEAD^1", CancellationToken.None);

        Assert.False(File.Exists(marker));
        Assert.Contains("-// before", diff, StringComparison.Ordinal);
        Assert.Contains("+// after", diff, StringComparison.Ordinal);

        await RunGitAsync(temp.Path, "diff", "--textconv", "HEAD^1...HEAD", "--");
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task ReadDiffAsync_ThrowsDiagnostic_WhenDiffExceedsConfiguredLimit()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        File.WriteAllText(Path.Join(temp.Path, "README.md"), "base" + Environment.NewLine);
        await RunGitAsync(temp.Path, "init");
        await RunGitAsync(temp.Path, "config", "user.email", "tests@example.invalid");
        await RunGitAsync(temp.Path, "config", "user.name", "AppSurface Tests");
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "initial");
        await File.WriteAllTextAsync(Path.Join(temp.Path, "README.md"), new string('x', 128));
        await RunGitAsync(temp.Path, "add", ".");
        await RunGitAsync(temp.Path, "commit", "-m", "change");

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => GitDiffReader.ReadDiffAsync(temp.Path, "HEAD^1", CancellationToken.None, maxBytes: 4));

        Assert.Contains("ASCOV010", exception.Message, StringComparison.Ordinal);
        Assert.Contains("too large", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PatchDiffSource_ForGitBase_ShouldRejectOversizedTestProviderOutput()
    {
        var source = PatchDiffSource.ForGitBase(
            "HEAD",
            "current",
            _ => Task.FromResult("too large"),
            maxBytes: 4);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => source.ReadAsync("unused", CancellationToken.None));

        Assert.Contains("ASCOV010", exception.Message, StringComparison.Ordinal);
        Assert.Contains("too large", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FindRepositoryRoot_ReturnsNearestGitDirectoryOrStartDirectory()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var nested = Path.Join(temp.Path, "src", "App");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(Path.Join(temp.Path, ".git"));
        using var noRepo = TempDirectory.Create("appsurface-coverage-no-repo-");

        var repositoryRoot = GitRepositoryRootResolver.FindRepositoryRoot(nested);
        var fallbackRoot = GitRepositoryRootResolver.FindRepositoryRoot(noRepo.Path);

        Assert.Equal(Path.GetFullPath(temp.Path), repositoryRoot);
        Assert.Equal(Path.GetFullPath(noRepo.Path), fallbackRoot);
    }

    [Fact]
    public void FindRepositoryRoot_AcceptsGitFileWorktreeMarker()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var nested = Path.Join(temp.Path, "src", "App");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Join(temp.Path, ".git"), "gitdir: /tmp/appsurface-worktree");

        var repositoryRoot = GitRepositoryRootResolver.FindRepositoryRoot(nested);

        Assert.Equal(Path.GetFullPath(temp.Path), repositoryRoot);
    }

    [Fact]
    public async Task EvaluateAsync_RejectsMissingCoverageFile_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var request = new CoverageGateRequest(Path.Join(temp.Path, "missing.xml"), temp.Path, 0, 0, false, null);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None));

        Assert.Contains("ASCOV001", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_RejectsBlankCoveragePath_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var request = new CoverageGateRequest(" ", temp.Path, 0, 0, false, null);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None));

        Assert.Contains("ASCOV001", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_RejectsInvalidPatchThresholdInRequest_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            0,
            0,
            false,
            null,
            new CoveragePatchRequest(temp.Path, "origin/main", 101, _ => Task.FromResult(string.Empty)));

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None));

        Assert.Contains("ASCOV007", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--min-patch-line", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_RejectsInvalidPatchBranchThresholdInRequest_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var request = new CoverageGateRequest(
            coverage,
            temp.Path,
            0,
            0,
            false,
            null,
            new CoveragePatchRequest(
                temp.Path,
                "origin/main",
                null,
                _ => Task.FromResult(string.Empty),
                MinPatchBranchPercent: 101));

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None));

        Assert.Contains("ASCOV007", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--min-patch-branch", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(100.01)]
    public async Task EvaluateAsync_RejectsInvalidToleranceInRequest_WithDiagnostic(decimal tolerance)
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null, null, tolerance);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None));

        Assert.Contains("ASCOV007", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--tolerance", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task EvaluateAsync_AcceptsToleranceRangeBoundaries(decimal tolerance)
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 100, 100, false, null, null, tolerance);

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.True(result.Passed);
        Assert.Equal(tolerance, result.TolerancePercent);
    }

    [Fact]
    public async Task EvaluateAsync_RejectsMalformedXml_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("<coverage lines-covered=\"1\"");
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None));

        Assert.Contains("ASCOV006", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Failed to parse", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_RejectsXmlWithoutCoverageRoot_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("<not-coverage />");
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None));

        Assert.Contains("ASCOV006", exception.Message, StringComparison.Ordinal);
        Assert.Contains("does not contain", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_RejectsOutOfRangeRate_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage line-rate="1.1" branch-rate="0.8" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None));

        Assert.Contains("ASCOV006", exception.Message, StringComparison.Ordinal);
        Assert.Contains("line-rate", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_RejectsOutOfRangeCounts_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="2" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None));

        Assert.Contains("ASCOV006", exception.Message, StringComparison.Ordinal);
        Assert.Contains("counts are out of range", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_RejectsZeroValidCoverage_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="0" lines-valid="0" branches-covered="0" branches-valid="1" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None));

        Assert.Contains("ASCOV006", exception.Message, StringComparison.Ordinal);
        Assert.Contains("zero valid", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_IgnoresCoberturaDtd_WhenCoverageUsesReportGeneratorHeader()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE coverage SYSTEM "http://cobertura.sourceforge.net/xml/coverage-04.dtd">
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null);

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.True(result.Passed);
    }

    [Fact]
    public async Task EvaluateAsync_ObservesCancellationWhileReadingCoverage()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 0, 0, false, null);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CoverageGateEvaluator.EvaluateAsync(request, cancellation.Token));
    }

    [Fact]
    public async Task AppendAsync_AppendsSanitizedGithubSummary()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var summary = Path.Join(temp.Path, "github-step-summary.md");
        var request = new CoverageGateRequest(Path.Join(temp.Path, "coverage.cobertura.xml"), temp.Path, 50, 50);
        var result = new CoverageGateResult(
            "coverage|with`markdown\u0001.cobertura.xml",
            new CoverageMetric(8, 10, 80),
            new CoverageMetric(7, 10, 70),
            50,
            50,
            true,
            Path.Join(temp.Path, "coverage-gate.json"),
            Path.Join(temp.Path, "coverage-gate.md"));

        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);
        await CoverageGithubSummaryWriter.AppendAsync(summary, result.MarkdownReportPath, CancellationToken.None);

        var text = File.ReadAllText(summary);
        Assert.Contains("Cobertura: coverage\\|with\\`markdown.cobertura.xml", text, StringComparison.Ordinal);
        Assert.Contains("coverage\\|with\\`markdown.cobertura.xml", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Cobertura: `", text, StringComparison.Ordinal);
        Assert.DoesNotContain('\u0001', text);
    }

    [Fact]
    public async Task AppendAsync_StripsControlsAndBoundsTheSummary()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var summary = Path.Join(temp.Path, "github-step-summary.md");
        var report = Path.Join(temp.Path, "coverage-gate.md");
        await File.WriteAllTextAsync(report, "prefix\u0001" + new string('a', 1024 * 1024));

        await CoverageGithubSummaryWriter.AppendAsync(summary, report, CancellationToken.None);

        var bytes = await File.ReadAllBytesAsync(summary);
        Assert.DoesNotContain('\u0001', Encoding.UTF8.GetString(bytes));
        Assert.True(bytes.Length <= (1024 * 1024) + Encoding.UTF8.GetByteCount(Environment.NewLine));
    }

    [Fact]
    public async Task WriteAsync_ThrowsDiagnostic_WhenGithubSummaryCannotBeWritten()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var request = new CoverageGateRequest(
            Path.Join(temp.Path, "coverage.cobertura.xml"),
            temp.Path,
            50,
            50);
        var result = new CoverageGateResult(
            Path.Join(temp.Path, "coverage.cobertura.xml"),
            new CoverageMetric(8, 10, 80),
            new CoverageMetric(7, 10, 70),
            50,
            50,
            true,
            Path.Join(temp.Path, "coverage-gate.json"),
            Path.Join(temp.Path, "coverage-gate.md"));

        await CoverageGateReportWriter.WriteAsync(result, request, CancellationToken.None);
        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            () => CoverageGithubSummaryWriter.AppendAsync(temp.Path, result.MarkdownReportPath, CancellationToken.None));

        Assert.Contains("ASCOV008", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateReportOutput_AllowsCoverageDirectory_WhenItIsCurrentDirectory()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var previous = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(temp.Path);
            var coverage = temp.WriteCoverage("<coverage lines-covered=\"1\" lines-valid=\"1\" branches-covered=\"1\" branches-valid=\"1\" />");

            CoverageOutputPathPolicy.ValidateReportOutput(coverage, temp.Path);
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }

    [Fact]
    public void ValidateReportOutput_RejectsCurrentDirectory_WhenItIsNotCoverageDirectory()
    {
        using var cwd = TempDirectory.Create("appsurface-coverage-cwd-");
        using var coverageDirectory = TempDirectory.Create("appsurface-coverage-input-");
        var previous = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(cwd.Path);
            var coverage = coverageDirectory.WriteCoverage("<coverage lines-covered=\"1\" lines-valid=\"1\" branches-covered=\"1\" branches-valid=\"1\" />");

            var exception = Assert.Throws<CommandException>(
                () => CoverageOutputPathPolicy.ValidateReportOutput(coverage, cwd.Path));

            Assert.Contains("ASCOV009", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }

    [Fact]
    public void ValidateReportOutput_RejectsExistingFile_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("<coverage lines-covered=\"1\" lines-valid=\"1\" branches-covered=\"1\" branches-valid=\"1\" />");
        var output = Path.Join(temp.Path, "coverage-output");
        File.WriteAllText(output, string.Empty);

        var exception = Assert.Throws<CommandException>(
            () => CoverageOutputPathPolicy.ValidateReportOutput(coverage, output));

        Assert.Contains("ASCOV009", exception.Message, StringComparison.Ordinal);
        Assert.Contains("coverage report directory", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateReportOutput_RejectsFilesystemRoot_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var coverage = temp.WriteCoverage("<coverage lines-covered=\"1\" lines-valid=\"1\" branches-covered=\"1\" branches-valid=\"1\" />");
        var root = Path.GetPathRoot(temp.Path);
        Assert.False(string.IsNullOrWhiteSpace(root));

        var exception = Assert.Throws<CommandException>(
            () => CoverageOutputPathPolicy.ValidateReportOutput(coverage, root!));

        Assert.Contains("ASCOV009", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateReportOutput_RejectsDirectoryContainingCoverageFile_WithDiagnostic()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var nested = Directory.CreateDirectory(Path.Join(temp.Path, "nested")).FullName;
        var coverage = Path.Join(nested, "coverage.cobertura.xml");
        File.WriteAllText(coverage, "<coverage lines-covered=\"1\" lines-valid=\"1\" branches-covered=\"1\" branches-valid=\"1\" />");

        var exception = Assert.Throws<CommandException>(
            () => CoverageOutputPathPolicy.ValidateReportOutput(coverage, temp.Path));

        Assert.Contains("ASCOV009", exception.Message, StringComparison.Ordinal);
        Assert.Contains("must not contain", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunGitAsync_WhenCommitFails_ReportsExecutedCommitArguments()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        await RunGitAsync(temp.Path, "init");
        await RunGitAsync(temp.Path, "config", "user.email", "tests@example.invalid");
        await RunGitAsync(temp.Path, "config", "user.name", "AppSurface Tests");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await RunGitAsync(temp.Path, "commit", "-m", "empty"));

        Assert.Contains(
            "git -c commit.gpgsign=false -c maintenance.auto=false -c gc.auto=0 commit -m empty failed:",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task TempDirectory_Dispose_RetriesWindowsFileLocks()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var path = temp.WriteCoverage("<coverage />");
        using var lockHandle = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var dispose = Task.Run(temp.Dispose);

        await Task.Delay(100);
        Assert.False(dispose.IsCompleted);

        lockHandle.Dispose();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(Directory.Exists(temp.Path));
    }

    [Fact]
    public void TempDirectory_Dispose_ClearsReadOnlyGitObjectAttributes_OnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = TempDirectory.Create("appsurface-coverage-gate-");
        var gitObjectsDirectory = Directory.CreateDirectory(Path.Join(temp.Path, ".git", "objects"));
        var gitObject = Path.Join(gitObjectsDirectory.FullName, "object");
        File.WriteAllText(gitObject, "object");
        File.SetAttributes(gitObject, FileAttributes.ReadOnly);

        temp.Dispose();

        Assert.False(Directory.Exists(temp.Path));
    }

    private static async Task RunGitAsync(string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        var executedArguments = new List<string>(arguments.Length + 2);
        if (arguments.Length > 0 && string.Equals(arguments[0], "commit", StringComparison.Ordinal))
        {
            executedArguments.Add("-c");
            executedArguments.Add("commit.gpgsign=false");
            // Git for Windows can run automatic maintenance after a commit and retain handles
            // under .git/objects after the commit process exits. Test repositories are temporary,
            // so disable maintenance and automatic GC to keep their cleanup deterministic.
            executedArguments.Add("-c");
            executedArguments.Add("maintenance.auto=false");
            executedArguments.Add("-c");
            executedArguments.Add("gc.auto=0");
        }

        foreach (var argument in arguments)
        {
            executedArguments.Add(argument);
        }

        foreach (var argument in executedArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start git.");
        var standardOutputTask = process.StandardOutput.ReadToEndAsync();
        var standardErrorTask = process.StandardError.ReadToEndAsync();
        var waitTask = process.WaitForExitAsync();
        await Task.WhenAll(standardOutputTask, standardErrorTask, waitTask);
        var standardError = await standardErrorTask;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', executedArguments)} failed: {standardError}");
        }
    }

    [Fact]
    public async Task EvaluateAsync_PassesWhenCoverageIsWithinTolerance()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-tolerance-");
        var coverage = temp.WriteCoverage("""
            <?xml version="1.0" encoding="utf-8"?>
            <coverage lines-covered="95" lines-valid="100" branches-covered="45" branches-valid="50" />
            """);
        // 95% line coverage, 95% threshold, 0.5% tolerance => effective = 94.5 => 95 >= 94.5 passes
        var request = new CoverageGateRequest(coverage, temp.Path, 95, 80, false, null, null, 0.5m);

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.True(result.Passed);
        Assert.Equal(95, result.LineCoverage.Percent);
        Assert.Equal(0.5m, result.TolerancePercent);
    }

    [Fact]
    public async Task ExecuteAsync_AppliesToleranceToConsoleOutput()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-tolerance-console-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="95" lines-valid="100" branches-covered="9" branches-valid="10" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 95,
            MinBranch = 80,
            Tolerance = 0.5m,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        var output = console.ReadOutputString();
        Assert.Contains("Coverage gate PASS", output, StringComparison.Ordinal);
        Assert.Contains("lines 95.00% >= 94.5%", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ThrowsWhenCoverageBelowThresholdMinusTolerance()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-tolerance-fail-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="93" lines-valid="100" branches-covered="9" branches-valid="10" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 95,
            MinBranch = 80,
            Tolerance = 0.5m,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV020", exception.Message, StringComparison.Ordinal);
        var output = console.ReadOutputString();
        Assert.Contains("Coverage gate FAIL", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_ToleranceZeroBehavesStrictly()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-zero-tol-");
        var coverage = temp.WriteCoverage("""
            <?xml version="1.0" encoding="utf-8"?>
            <coverage lines-covered="94" lines-valid="100" branches-covered="45" branches-valid="50" />
            """);
        var request = new CoverageGateRequest(coverage, temp.Path, 95, 80, false, null, null, 0m);

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.False(result.Passed);
        Assert.Equal(0m, result.TolerancePercent);
    }

    [Fact]
    public async Task EvaluateAsync_ClampsToleranceAdjustedThresholdAtZero()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-tol-exceed-");
        var coverage = temp.WriteCoverage("""
            <?xml version="1.0" encoding="utf-8"?>
            <coverage lines-covered="10" lines-valid="100" branches-covered="45" branches-valid="50" />
            """);
        // 10% coverage, 0.5% threshold, 0.5% tolerance => effective = max(0, 0.5 - 0.5) = 0 => 10 >= 0 passes
        var request = new CoverageGateRequest(coverage, temp.Path, 0.5m, 80, false, null, null, 0.5m);

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.True(result.Passed);
        Assert.Equal(10, result.LineCoverage.Percent);
    }

    [Fact]
    public async Task EvaluateAsync_AppliesToleranceToPatchLineAndBranchThresholds()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-patch-tolerance-");
        var request = CreatePatchToleranceRequest(temp, 0.5m);

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.True(result.Passed);
        Assert.Equal(50m, result.PatchLineCoverage?.Percent);
        Assert.Equal(50m, result.PatchBranchCoverage?.Percent);
    }

    [Fact]
    public async Task EvaluateAsync_RequiresStrictPatchLineAndBranchThresholdsWhenToleranceIsZero()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-patch-tolerance-");
        var request = CreatePatchToleranceRequest(temp, 0m);

        var result = await CoverageGateEvaluator.EvaluateAsync(request, CancellationToken.None);

        Assert.False(result.Passed);
        Assert.Equal(50m, result.PatchLineCoverage?.Percent);
        Assert.Equal(50m, result.PatchBranchCoverage?.Percent);
    }

    [Fact]
    public async Task ExecuteAsync_SupportsCustomToleranceViaCommandLine()
    {
        using var temp = TempDirectory.Create("appsurface-coverage-gate-custom-tol-");
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="94" lines-valid="100" branches-covered="9" branches-valid="10" />
            """);
        var command = new CoverageGateCommand
        {
            CoveragePath = coverage,
            OutputDirectory = temp.Path,
            MinLine = 95,
            MinBranch = 80,
            Tolerance = 1.5m,
            NoGithubSummary = true
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        var output = console.ReadOutputString();
        Assert.Contains("Coverage gate PASS", output, StringComparison.Ordinal);
        Assert.Contains("lines 94.00% >= 93.5%", output, StringComparison.Ordinal);
    }

    private static CoverageGateRequest CreatePatchToleranceRequest(TempDirectory temp, decimal tolerance)
    {
        var coverage = temp.WriteCoverage("""
            <coverage lines-covered="2" lines-valid="2" branches-covered="4" branches-valid="4">
              <packages>
                <package name="Example">
                  <classes>
                    <class name="Example.Foo" filename="src/Foo.cs">
                      <lines>
                        <line number="1" hits="1" branch="true" condition-coverage="100% (2/2)" />
                        <line number="2" hits="0" branch="true" condition-coverage="0% (0/2)" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """);
        return new CoverageGateRequest(
            coverage,
            temp.Path,
            100,
            100,
            false,
            null,
            new CoveragePatchRequest(
                temp.Path,
                "origin/main",
                50.5m,
                _ => Task.FromResult("""
                    diff --git a/src/Foo.cs b/src/Foo.cs
                    index 0000000..1111111 100644
                    --- a/src/Foo.cs
                    +++ b/src/Foo.cs
                    @@ -0,0 +1,2 @@
                    +covered
                    +uncovered
                    """),
                MinPatchBranchPercent: 50.5m),
            tolerance);
    }

    [DllImport("libSystem.B.dylib", EntryPoint = "link", SetLastError = true)]
    private static extern int CreateHardLink(string existingPath, string newPath);

    private sealed class TempDirectory : IDisposable
    {
        private const int MaxDeleteAttempts = 100;

        private const int DeleteRetryDelayMilliseconds = 50;

        private TempDirectory(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static TempDirectory Create(string prefix)
        {
            var safePrefix = System.IO.Path.GetFileName(prefix);
            var path = System.IO.Path.Join(
                System.IO.Path.GetTempPath(),
                safePrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new TempDirectory(path);
        }

        public string WriteCoverage(string contents)
        {
            var path = System.IO.Path.Join(Path, "coverage.cobertura.xml");
            File.WriteAllText(path, contents);
            return path;
        }

        public void Dispose()
        {
            for (var attempt = 0; Directory.Exists(Path); attempt++)
            {
                try
                {
                    ClearReadOnlyGitObjectAttributes();
                    Directory.Delete(Path, recursive: true);
                }
                catch (IOException) when (attempt < MaxDeleteAttempts - 1)
                {
                    Thread.Sleep(DeleteRetryDelayMilliseconds);
                }
                catch (UnauthorizedAccessException) when (attempt < MaxDeleteAttempts - 1)
                {
                    Thread.Sleep(DeleteRetryDelayMilliseconds);
                }
            }
        }

        private void ClearReadOnlyGitObjectAttributes()
        {
            var gitObjectsDirectory = System.IO.Path.Join(Path, ".git", "objects");
            if (!Directory.Exists(gitObjectsDirectory))
            {
                return;
            }

            foreach (var gitObject in Directory.EnumerateFiles(gitObjectsDirectory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(gitObject, File.GetAttributes(gitObject) & ~FileAttributes.ReadOnly);
            }
        }
    }
}
