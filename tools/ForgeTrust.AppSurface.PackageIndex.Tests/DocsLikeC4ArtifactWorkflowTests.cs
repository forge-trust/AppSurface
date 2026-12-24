using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.PackageIndex.Tests;

public sealed partial class PackageArtifactValidationTests
{
    private const string LikeC4Project = "Web/ForgeTrust.AppSurface.Docs.LikeC4/ForgeTrust.AppSurface.Docs.LikeC4.csproj";
    private const string LikeC4Package = "ForgeTrust.AppSurface.Docs.LikeC4";

    [Fact]
    public void RequireSinglePassingLikeC4BrowserTest_RejectsMissingReport()
    {
        var reportPath = TestPathUtils.PathUnder(_repositoryRoot, "browser.trx");

        var error = Assert.Throws<PackageIndexException>(
            () => DocsLikeC4PackageConsumerProof.RequireSinglePassingLikeC4BrowserTest(reportPath));

        Assert.Equal($"LikeC4 packed consumer Playwright proof did not write its TRX report: {reportPath}.", error.Message);
    }

    [Fact]
    public void RequireSinglePassingLikeC4BrowserTest_RejectsMalformedReport()
    {
        var reportPath = TestPathUtils.PathUnder(_repositoryRoot, "browser.trx");
        File.WriteAllText(reportPath, "<TestRun>");

        var error = Assert.Throws<PackageIndexException>(
            () => DocsLikeC4PackageConsumerProof.RequireSinglePassingLikeC4BrowserTest(reportPath));

        Assert.StartsWith($"LikeC4 packed consumer Playwright proof wrote invalid TRX results at {reportPath}: ", error.Message);
    }

    [Theory]
    [InlineData("", 0, "")]
    [InlineData("<UnitTestResult outcome=\"NotExecuted\" />", 1, "NotExecuted")]
    [InlineData("<UnitTestResult outcome=\"Failed\" />", 1, "Failed")]
    [InlineData("<UnitTestResult />", 1, "unknown")]
    [InlineData("<UnitTestResult outcome=\"Unknown\" />", 1, "Unknown")]
    [InlineData("<UnitTestResult outcome=\"Passed\" /><UnitTestResult outcome=\"Passed\" />", 2, "Passed, Passed")]
    public void RequireSinglePassingLikeC4BrowserTest_RejectsInvalidResults(string results, int count, string outcomes)
    {
        var reportPath = TestPathUtils.PathUnder(_repositoryRoot, "browser.trx");
        File.WriteAllText(reportPath, $"<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>{results}</Results></TestRun>");

        var error = Assert.Throws<PackageIndexException>(
            () => DocsLikeC4PackageConsumerProof.RequireSinglePassingLikeC4BrowserTest(reportPath));

        Assert.Equal(
            $"LikeC4 packed consumer Playwright proof must report exactly one passed test and zero skipped tests. Found {count} result(s) with outcome(s): {outcomes}. TRX: {reportPath}.",
            error.Message);
    }

    [Theory]
    [InlineData("Passed")]
    [InlineData("passed")]
    [InlineData("PASSED")]
    public void RequireSinglePassingLikeC4BrowserTest_AcceptsOnePassedResultRegardlessOfCase(string outcome)
    {
        var reportPath = TestPathUtils.PathUnder(_repositoryRoot, "browser.trx");
        File.WriteAllText(
            reportPath,
            $"<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results><UnitTestResult outcome=\"{outcome}\" /></Results></TestRun>");

        DocsLikeC4PackageConsumerProof.RequireSinglePassingLikeC4BrowserTest(reportPath);
    }

    /// <summary>Outcomes of the consumer and browser steps before manifest publication.</summary>
    public enum LikeC4ProofCase
    {
        /// <summary>Both commands succeed and the proof is published.</summary>
        Passed,

        /// <summary>The consumer command fails before the browser check.</summary>
        ConsumerFailed,

        /// <summary>The consumer command succeeds without its report.</summary>
        MissingReport,

        /// <summary>The browser command fails.</summary>
        BrowserFailed,

        /// <summary>The browser test reports a skipped result.</summary>
        BrowserSkipped,

        /// <summary>The browser fails and its failure cannot be appended.</summary>
        FailureReportUnwritable,

        /// <summary>The browser succeeds but its result cannot be appended.</summary>
        SuccessReportUnwritable
    }

    [Theory]
    [InlineData(LikeC4ProofCase.Passed)]
    [InlineData(LikeC4ProofCase.ConsumerFailed)]
    [InlineData(LikeC4ProofCase.MissingReport)]
    [InlineData(LikeC4ProofCase.BrowserFailed)]
    [InlineData(LikeC4ProofCase.BrowserSkipped)]
    [InlineData(LikeC4ProofCase.FailureReportUnwritable)]
    [InlineData(LikeC4ProofCase.SuccessReportUnwritable)]
    public async Task LikeC4PackedConsumerRunsBeforeTheManifestAndReleasesItsPrivateWorkspace(LikeC4ProofCase proofOutcome)
    {
        await WriteFileAsync("packages/package-index.yml", $$"""
            packages:
              - project: {{WebProject}}
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 0
                use_when: Host an AppSurface web application.
                includes: Shared web hosting components.
                does_not_include: LikeC4 authoring.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
            {{LikeC4PackageEntry(order: 10)}}
            """);
        await WriteFileAsync(WebProject, "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# AppSurface Web");
        await WriteLikeC4ProjectAsync();
        await WriteFileAsync("packages/third-party-payloads.yml", $$"""
            schema_version: 1
            audits:
            {{LikeC4Audit}}
            """);

        var request = CreatePackageWorkflowRequest();
        var artifacts = request.ArtifactsOutputPath;
        var reportPath = Path.ChangeExtension(request.DocsProofReportPath, "likec4.md");
        Directory.CreateDirectory(artifacts);
        await File.WriteAllTextAsync(reportPath, "stale success");
        await File.WriteAllTextAsync(
            Path.ChangeExtension(reportPath, "browser.trx"),
            "<TestRun><Results><UnitTestResult testName=\"stale passing browser proof\" outcome=\"Passed\" /></Results></TestRun>");
        await File.WriteAllTextAsync(request.ArtifactManifestPath, "stale manifest");
        var runner = new LikeC4ArtifactCommandRunner(request, reportPath, proofOutcome);
        var workflow = new PackageArtifactWorkflow(
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                [WebProject] = CreateMetadata(WebProject, WebPackage),
                [LikeC4Project] = CreateMetadata(LikeC4Project, LikeC4Package)
            }),
            runner,
            new PackageArtifactValidator(),
            new RecordingCoverageCliConsumerProofWorkflow(succeeded: true),
            new RecordingDocsPackageConsumerProofWorkflow(succeeded: true));

        if (proofOutcome == LikeC4ProofCase.SuccessReportUnwritable)
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => workflow.RunAsync(request));

            Assert.True(error is IOException or UnauthorizedAccessException, error.ToString());
            Assert.True(Directory.Exists(reportPath));
            Assert.False(File.Exists(request.ArtifactManifestPath));
        }
        else if (proofOutcome != LikeC4ProofCase.Passed)
        {
            var error = await Assert.ThrowsAsync<PackageIndexException>(() => workflow.RunAsync(request));
            Assert.Contains(
                proofOutcome switch
                {
                    LikeC4ProofCase.ConsumerFailed => "simulated LikeC4 consumer",
                    LikeC4ProofCase.MissingReport => "did not write its report",
                    LikeC4ProofCase.BrowserFailed or LikeC4ProofCase.FailureReportUnwritable => "simulated LikeC4 browser proof",
                    LikeC4ProofCase.BrowserSkipped => "zero skipped tests",
                    _ => throw new InvalidOperationException($"Unknown proof outcome '{proofOutcome}'.")
                },
                error.Message,
                StringComparison.Ordinal);
            Assert.False(File.Exists(request.ArtifactManifestPath));
            if (proofOutcome is LikeC4ProofCase.BrowserFailed or LikeC4ProofCase.BrowserSkipped)
            {
                var failedProof = await File.ReadAllTextAsync(reportPath);
                Assert.Contains("Status: **failed**", failedProof, StringComparison.Ordinal);
            }
        }
        else
        {
            var report = await workflow.RunAsync(request);
            Assert.Single(report.Entries, entry => entry.PackageId == LikeC4Package);
            Assert.True(File.Exists(request.ArtifactManifestPath));
            var completedProof = await File.ReadAllTextAsync(reportPath);
            Assert.Contains("fresh proof", completedProof, StringComparison.Ordinal);
            Assert.Contains("Status: **passed**", completedProof, StringComparison.Ordinal);
            Assert.Contains("zero skipped tests", completedProof, StringComparison.Ordinal);
            Assert.True(File.Exists(TestPathUtils.PathUnder(artifacts, "docs-proof.likec4.browser.trx")));
        }

        Assert.NotNull(runner.Workspace);
        Assert.False(Directory.Exists(runner.Workspace));
    }

    private static string LikeC4PackageEntry(int order) => $$"""
              - project: {{LikeC4Project}}
                product_family: appsurface
                classification: public
                publish_decision: publish
                release_status: public_preview
                commercial_status: commercial_ready
                release_notes_path: releases/unreleased.md
                order: {{order}}
                use_when: Render approved architecture views.
                includes: The Docs model viewer.
                does_not_include: Host authentication.
                start_here_path: Web/ForgeTrust.AppSurface.Docs.LikeC4/README.md
            """;

    private const string LikeC4Audit = $$"""
              - id: likec4-workflow-fixture
                package_id: {{LikeC4Package}}
                applies_to:
                  - README.md
                evidence_kind: fixture_audit
                source_paths:
                  - packages/package-index.yml
                reason: Prove candidate sequencing using a synthetic archive.
                reviewed_on: 2026-12-12
                source: test fixture
                revalidate_when: fixture changes.
            """;

    private async Task WriteLikeC4ProjectAsync()
    {
        await WriteFileAsync(LikeC4Project, "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Docs.LikeC4/README.md", "# LikeC4");
        await WriteFileAsync("releases/unreleased.md", "# Unreleased");
    }

    private sealed class LikeC4ArtifactCommandRunner(
        PackageArtifactRequest workflow, string reportPath, LikeC4ProofCase proofOutcome) : ICommandRunner
    {
        public string? Workspace { get; private set; }

        public Task<CommandRunResult> RunAsync(CommandRunRequest request, CancellationToken cancellationToken)
        {
            if (request.OperationName == "dotnet pack")
            {
                var packageIds = ReadPackProjects(request).Select(projectPath =>
                    projectPath.EndsWith(LikeC4Project, StringComparison.Ordinal) ? LikeC4Package : WebPackage);
                foreach (var packageId in packageIds)
                {
                    WritePackage(workflow.ArtifactsOutputPath, packageId, workflow.PackageVersion, EmptyDependencies);
                }
            }

            if (request.OperationName == "LikeC4 packed consumer proof")
            {
                Assert.False(File.Exists(reportPath));
                Assert.False(File.Exists(Path.ChangeExtension(reportPath, "browser.trx")));
                Assert.False(File.Exists(workflow.ArtifactManifestPath));
                Assert.True(File.Exists(TestPathUtils.PathUnder(
                    workflow.ArtifactsOutputPath, $"{LikeC4Package}.{workflow.PackageVersion}.nupkg")));
                Assert.Equal("bash", request.FileName);
                Workspace = request.Arguments[6];
                Assert.True(Directory.Exists(Workspace));
                Assert.Equal(
                    [
                        "scripts/verify-docs-likec4-package-consumer.sh",
                        "--artifacts", workflow.ArtifactsOutputPath,
                        "--package-version", workflow.PackageVersion,
                        "--work-directory", Workspace,
                        "--report-path", reportPath
                    ],
                    request.Arguments);
                Assert.Equal(20 * 60 * 1_000, request.TimeoutMilliseconds);
                if (proofOutcome == LikeC4ProofCase.ConsumerFailed)
                {
                    throw new PackageIndexException("simulated LikeC4 consumer proof failure");
                }

                if (proofOutcome != LikeC4ProofCase.MissingReport)
                {
                    File.WriteAllText(reportPath, "fresh proof");
                }
            }

            if (request.OperationName == "LikeC4 packed consumer Playwright proof")
            {
                Assert.True(File.Exists(reportPath));
                Assert.False(File.Exists(workflow.ArtifactManifestPath));
                Assert.True(Directory.Exists(Workspace));
                Assert.Equal("dotnet", request.FileName);
                Assert.Equal(
                    [
                        "test",
                        "Web/ForgeTrust.RazorWire.IntegrationTests/ForgeTrust.RazorWire.IntegrationTests.csproj",
                        "--configuration", "Release",
                        "--no-build",
                        "--no-restore",
                        "--filter", "FullyQualifiedName~AppSurfaceDocsLikeC4PackageConsumerPlaywrightTests",
                        "--logger", "trx;LogFileName=docs-proof.likec4.browser.trx",
                        "--results-directory", workflow.ArtifactsOutputPath
                    ],
                    request.Arguments);
                Assert.Equal(Workspace, request.Environment!["APPSURFACE_DOCS_LIKEC4_PROOF_DIRECTORY"]);

                if (proofOutcome is LikeC4ProofCase.BrowserFailed or LikeC4ProofCase.FailureReportUnwritable)
                {
                    if (proofOutcome == LikeC4ProofCase.FailureReportUnwritable)
                    {
                        File.Delete(reportPath);
                        Directory.CreateDirectory(reportPath);
                    }

                    throw new PackageIndexException("simulated LikeC4 browser proof failure");
                }

                var outcome = proofOutcome == LikeC4ProofCase.BrowserSkipped ? "NotExecuted" : "Passed";
                File.WriteAllText(
                    TestPathUtils.PathUnder(workflow.ArtifactsOutputPath, "docs-proof.likec4.browser.trx"),
                    $"<TestRun><Results><UnitTestResult testName=\"package browser proof\" outcome=\"{outcome}\" /></Results></TestRun>");
                if (proofOutcome == LikeC4ProofCase.SuccessReportUnwritable)
                {
                    File.Delete(reportPath);
                    Directory.CreateDirectory(reportPath);
                }
            }

            return Task.FromResult(new CommandRunResult(string.Empty, string.Empty));
        }
    }
}
