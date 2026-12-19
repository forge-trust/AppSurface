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

    [Theory]
    [InlineData("passed")]
    [InlineData("command-failed")]
    [InlineData("missing-report")]
    [InlineData("browser-command-failed")]
    [InlineData("browser-skipped")]
    public async Task LikeC4PackedConsumerRunsBeforeTheManifestAndReleasesItsPrivateWorkspace(string proofOutcome)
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
              - project: {{LikeC4Project}}
                product_family: appsurface
                classification: public
                publish_decision: publish
                release_status: public_preview
                commercial_status: commercial_ready
                release_notes_path: releases/unreleased.md
                order: 10
                use_when: Render approved architecture views.
                includes: The Docs model viewer.
                does_not_include: Host authentication.
                start_here_path: Web/ForgeTrust.AppSurface.Docs.LikeC4/README.md
            """);
        await WriteFileAsync(WebProject, "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# AppSurface Web");
        await WriteFileAsync(LikeC4Project, "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Docs.LikeC4/README.md", "# LikeC4");
        await WriteFileAsync("releases/unreleased.md", "# Unreleased");
        await WriteFileAsync("packages/third-party-payloads.yml", $$"""
            schema_version: 1
            audits:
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
            """);

        var artifacts = TestPathUtils.PathUnder(_repositoryRoot, "artifacts");
        var docsReport = TestPathUtils.PathUnder(artifacts, "docs-proof.md");
        var request = new PackageArtifactRequest(
            _repositoryRoot,
            ManifestPath,
            artifacts,
            TestPathUtils.PathUnder(artifacts, "package-validation-report.md"),
            PackageVersion,
            TestPathUtils.PathUnder(artifacts, "package-artifact-manifest.json"),
            TestPathUtils.PathUnder(artifacts, "coverage-proof"),
            TestPathUtils.PathUnder(artifacts, "coverage-proof.md"),
            TestPathUtils.PathUnder(artifacts, "docs-proof"),
            docsReport,
            "https://api.nuget.org/v3/index.json");
        var reportPath = Path.ChangeExtension(docsReport, "likec4.md");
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

        if (proofOutcome != "passed")
        {
            var error = await Assert.ThrowsAsync<PackageIndexException>(() => workflow.RunAsync(request));
            Assert.Contains(
                proofOutcome switch
                {
                    "command-failed" => "simulated LikeC4 consumer",
                    "missing-report" => "did not write its report",
                    "browser-command-failed" => "simulated LikeC4 browser proof",
                    "browser-skipped" => "zero skipped tests",
                    _ => throw new InvalidOperationException($"Unknown proof outcome '{proofOutcome}'.")
                },
                error.Message,
                StringComparison.Ordinal);
            Assert.False(File.Exists(request.ArtifactManifestPath));
            if (proofOutcome is "browser-command-failed" or "browser-skipped")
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

    private sealed class LikeC4ArtifactCommandRunner(
        PackageArtifactRequest workflow, string reportPath, string proofOutcome) : ICommandRunner
    {
        public string? Workspace { get; private set; }

        public Task<CommandRunResult> RunAsync(CommandRunRequest request, CancellationToken cancellationToken)
        {
            if (request.OperationName == "dotnet pack")
            {
                var packageId = request.Arguments[1].EndsWith(LikeC4Project, StringComparison.Ordinal)
                    ? LikeC4Package
                    : WebPackage;
                WritePackage(workflow.ArtifactsOutputPath, packageId, workflow.PackageVersion, EmptyDependencies);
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
                if (proofOutcome == "command-failed")
                {
                    throw new PackageIndexException("simulated LikeC4 consumer proof failure");
                }

                if (proofOutcome is not ("command-failed" or "missing-report"))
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

                if (proofOutcome == "browser-command-failed")
                {
                    throw new PackageIndexException("simulated LikeC4 browser proof failure");
                }

                var outcome = proofOutcome == "browser-skipped" ? "NotExecuted" : "Passed";
                File.WriteAllText(
                    TestPathUtils.PathUnder(workflow.ArtifactsOutputPath, "docs-proof.likec4.browser.trx"),
                    $"<TestRun><Results><UnitTestResult testName=\"package browser proof\" outcome=\"{outcome}\" /></Results></TestRun>");
            }

            return Task.FromResult(new CommandRunResult(string.Empty, string.Empty));
        }
    }
}
