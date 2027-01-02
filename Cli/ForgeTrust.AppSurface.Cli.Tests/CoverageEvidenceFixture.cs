using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Simulates a single-project coverage run for inventory, publication and receipt tests.</summary>
/// <remarks>Use the SDK fixtures when the real test driver or report format is under test.</remarks>
internal static class CoverageEvidenceFixture
{
    /// <summary>Identical raw and merged output for assertions about the published bytes.</summary>
    internal const string Cobertura = "<coverage lines-covered=\"10\" lines-valid=\"10\" branches-covered=\"10\" branches-valid=\"10\" line-rate=\"1\" branch-rate=\"1\"><packages /></coverage>";

    /// <summary>Completes each lease and writes synthetic collector and optional JUnit output.</summary>
    /// <param name="projectPath">Single project returned by solution listing.</param>
    /// <param name="onTestInvocationAsync">Optional work to await after counting a test command and before writing its results.</param>
    internal sealed class ProcessRunner(string projectPath, Func<CancellationToken, Task>? onTestInvocationAsync = null)
        : ICoverageRunProcessRunner
    {
        /// <summary>Runs a synchronous fixture mutation before writing the test results.</summary>
        /// <param name="projectPath">Single project returned by solution listing.</param>
        /// <param name="onTestInvocation">Mutation to apply for each test command.</param>
        internal ProcessRunner(string projectPath, Action onTestInvocation)
            : this(projectPath, _ =>
            {
                onTestInvocation();
                return Task.CompletedTask;
            })
        {
        }

        /// <summary>Number of commands, including project discovery and evaluation.</summary>
        internal int InvocationCount { get; private set; }

        /// <summary>Number of test commands alone, used to distinguish execution from reuse.</summary>
        internal int TestInvocationCount { get; private set; }

        /// <inheritdoc />
        public async Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
        {
            InvocationCount++;
            request.Lease.Complete();
            if (request.Arguments[0] == "sln") return new(0, $"Project(s)\n----------\n{projectPath}\n");
            if (request.Arguments[0] == "msbuild")
            {
                return CoverageCapabilityFixture.Evaluate(request);
            }
            if (request.OutputFile is not null)
                await File.WriteAllTextAsync(request.OutputFile, "fixture process output", cancellationToken);
            if (request.Arguments[0] == "test")
            {
                TestInvocationCount++;
                if (onTestInvocationAsync is not null)
                    await onTestInvocationAsync(cancellationToken);
                var resultIndex = request.Arguments.ToList().IndexOf("--results-directory");
                var raw = TestPathUtils.PathUnder(request.Arguments[resultIndex + 1], "collector");
                Directory.CreateDirectory(raw);
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(raw, "coverage.cobertura.xml"), Cobertura, cancellationToken);
                var junitLogger = request.Arguments.FirstOrDefault(argument => argument.StartsWith("--logger:junit;LogFilePath=", StringComparison.Ordinal));
                if (junitLogger is not null)
                {
                    var junitPath = junitLogger["--logger:junit;LogFilePath=".Length..];
                    Directory.CreateDirectory(Path.GetDirectoryName(junitPath)!);
                    await File.WriteAllTextAsync(junitPath, "<testsuites><testsuite tests=\"1\" /></testsuites>", cancellationToken);
                }
            }
            return new(0, "fixture output");
        }
    }

    /// <summary>Writes fixed summary and Cobertura files regardless of the input reports.</summary>
    internal sealed class ReportGenerator : ICoverageRunReportGenerator
    {
        /// <inheritdoc />
        public async Task<CoverageRunMergeResult> MergeAsync(IReadOnlyList<string> coverageFiles, string outputDirectory, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(outputDirectory);
            var cobertura = TestPathUtils.PathUnder(outputDirectory, "Cobertura.xml");
            var summary = TestPathUtils.PathUnder(outputDirectory, "Summary.txt");
            await File.WriteAllTextAsync(cobertura, Cobertura, cancellationToken);
            await File.WriteAllTextAsync(summary, "fixture summary", cancellationToken);
            return new(0, cobertura, summary);
        }
    }
}
