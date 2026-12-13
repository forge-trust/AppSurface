using System.Text;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.PackageIndex;

/// <summary>
/// Coordinates package artifact packing and validation without publishing to NuGet.
/// </summary>
internal sealed class PackageArtifactWorkflow
{
    private const string TailwindMainPackageId = "ForgeTrust.AppSurface.Web.Tailwind";
    private const string DocsLikeC4PackageId = "ForgeTrust.AppSurface.Docs.LikeC4";
    private const string CloudTasksPackageId = "ForgeTrust.AppSurface.Durable.GoogleCloudTasks";

    internal const int RestoreTimeoutMilliseconds = 180_000;
    internal const int BuildTimeoutMilliseconds = 300_000;
    internal const int PackTimeoutMilliseconds = 180_000;
    internal const int TailwindConsumerProofTimeoutMilliseconds = 240_000;

    private readonly PackagePublishPlanResolver _planResolver;
    private readonly ICommandRunner _commandRunner;
    private readonly PackageArtifactValidator _validator;
    private readonly ICoverageCliConsumerProofWorkflow _coverageProofWorkflow;
    private readonly IDocsPackageConsumerProofWorkflow _docsProofWorkflow;
    private readonly PackagePayloadInventoryLoader _payloadInventoryLoader;
    private readonly Func<CloudTasksPackageConsumerProofRequest, PackageArtifactValidationReport, CancellationToken, Task> _cloudTasksProof;
    private readonly PackageArtifactManifestWriter _artifactManifestWriter;
    private readonly Func<string, string, CancellationToken, Task> _sourceIdentityVerifier;
    private readonly Func<DurableTemplateConsumerProofRequest, IReadOnlyList<PackageArtifactValidationReportEntry>, CancellationToken, Task<DurableTemplateProofReceipt>> _templateProof;

    /// <summary>
    /// Creates a package artifact workflow.
    /// </summary>
    /// <param name="planResolver">Resolver for the manifest-backed publish plan.</param>
    /// <param name="commandRunner">External command runner for restore, build, and pack operations.</param>
    /// <param name="validator">Package artifact validator.</param>
    /// <param name="coverageProofWorkflow">
    /// Packaged coverage CLI proof that installs the validated CLI artifact in a clean consumer fixture before
    /// protected publish jobs can consume the artifact manifest.
    /// </param>
    /// <param name="docsProofWorkflow">
    /// Packed Docs consumer proof that restores the validated Docs artifact in an independent locked consumer before
    /// protected publish jobs can consume the artifact manifest.
    /// </param>
    /// <param name="sourceIdentityVerifier">
    /// Optional exact-source verifier. Production defaults to <see cref="TailwindSourceIdentity.RequireAsync"/>;
    /// tests may supply a deterministic verifier to exercise downstream producer-evidence behavior without creating
    /// a Git checkout whose commit must match the test assembly's build stamp.
    /// </param>
    /// <param name="templateProof">
    /// Optional installed-template proof seam. Production runs the bounded native consumer workflow and retains its
    /// receipt; tests may supply a deterministic proof to verify packing, cleanup and manifest withholding. A failed
    /// receipt prevents manifest creation. The delegate receives only validated archives and owns its proof cleanup.
    /// </param>
    /// <param name="cloudTasksProof">
    /// Optional packed Cloud Tasks consumer proof seam. Production restores and builds public-API consumers from the
    /// exact validated local archive and compares the packed neutral Durable graph with the selected source snapshot.
    /// </param>
    internal PackageArtifactWorkflow(
        PackagePublishPlanResolver planResolver,
        ICommandRunner commandRunner,
        PackageArtifactValidator validator,
        ICoverageCliConsumerProofWorkflow coverageProofWorkflow,
        IDocsPackageConsumerProofWorkflow docsProofWorkflow,
        Func<string, string, CancellationToken, Task>? sourceIdentityVerifier = null,
        Func<DurableTemplateConsumerProofRequest, IReadOnlyList<PackageArtifactValidationReportEntry>, CancellationToken, Task<DurableTemplateProofReceipt>>? templateProof = null,
        Func<CloudTasksPackageConsumerProofRequest, PackageArtifactValidationReport, CancellationToken, Task>? cloudTasksProof = null)
    {
        _planResolver = planResolver;
        _commandRunner = commandRunner;
        _validator = validator;
        _coverageProofWorkflow = coverageProofWorkflow;
        _docsProofWorkflow = docsProofWorkflow;
        _payloadInventoryLoader = new PackagePayloadInventoryLoader();
        _cloudTasksProof = cloudTasksProof ?? (async (request, report, token) =>
            _ = await new CloudTasksPackageConsumerProof(_commandRunner).RunAsync(request, report, token));
        _artifactManifestWriter = new PackageArtifactManifestWriter();
        _sourceIdentityVerifier = sourceIdentityVerifier ?? TailwindSourceIdentity.RequireAsync;
        _templateProof = templateProof ?? ((request, artifacts, token) =>
            new DurableTemplateConsumerProof(new CliWrapCommandRunner()).RunAsync(request, artifacts, cancellationToken: token));
    }

    /// <summary>
    /// Packs and validates package artifacts.
    /// </summary>
    /// <param name="request">Artifact workflow request.</param>
    /// <param name="cancellationToken">Cancellation token propagated to external commands and file writes.</param>
    /// <returns>Successful validation report.</returns>
    internal async Task<PackageArtifactValidationReport> RunAsync(
        PackageArtifactRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateRequest(request);
        PackageVersionValidator.Require(request.PackageVersion, PackageVersionPolicy.StableOrPrereleaseNoBuildMetadata);
        var producerIdentityCount = new[] { request.RepositoryId, request.ProducerRunId, request.ProducerAttempt, request.SourceCommit }
            .Count(static value => !string.IsNullOrWhiteSpace(value));
        if (producerIdentityCount is not 0 and not 4)
            throw new PackageIndexException("Producer identity flags must be supplied together: --repository-id, --producer-run-id, --producer-attempt, and --source-commit.");
        if (producerIdentityCount == 4)
        {
            TailwindProofSubjectService.ValidateProducerContext(request.RepositoryId!, request.ProducerRunId!, request.ProducerAttempt!, request.SourceCommit!);
            await _sourceIdentityVerifier(request.RepositoryRoot, request.SourceCommit!, cancellationToken);
        }
        PackageProofWorkDirectory.RequireDisjoint(
            request.CoverageProofWorkDirectory,
            request.DocsProofWorkDirectory);
        var tailwindProofWorkDirectory = Path.Join(Path.GetTempPath(), "appsurface-tailwind-package-consumer-proof", Guid.NewGuid().ToString("N"));
        var tailwindProofReportPath = Path.Join(request.ArtifactsOutputPath, "tailwind-package-consumer-proof.md");
        PackageProofWorkDirectory.RequireDisjoint(
            tailwindProofWorkDirectory,
            request.CoverageProofWorkDirectory);
        PackageProofWorkDirectory.RequireDisjoint(
            tailwindProofWorkDirectory,
            request.DocsProofWorkDirectory);
        PackageProofWorkDirectory.Prepare(
            request.CoverageProofWorkDirectory,
            request.RepositoryRoot,
            request.ArtifactsOutputPath);
        PackageProofWorkDirectory.Prepare(
            request.DocsProofWorkDirectory,
            request.RepositoryRoot,
            request.ArtifactsOutputPath);

        var plan = await _planResolver.ResolveAsync(
            request.RepositoryRoot,
            request.ManifestPath,
            cancellationToken,
            includeReadinessBlockedForVerification: true);
        var payloadInventory = await _payloadInventoryLoader.LoadAsync(
            request.RepositoryRoot,
            cancellationToken);

        Directory.CreateDirectory(request.ArtifactsOutputPath);
        CleanPackageArtifacts(request.ArtifactsOutputPath);
        DeleteArtifactManifest(request.ArtifactManifestPath);
        DeleteFileIfPresent(Path.Join(request.ArtifactsOutputPath, CloudTasksPackageConsumerProof.ReportFileName));
        var likeC4ProofReportPath = Path.ChangeExtension(request.DocsProofReportPath, "likec4.md");
        DeleteFileIfPresent(likeC4ProofReportPath);
        DeleteFileIfPresent(Path.ChangeExtension(likeC4ProofReportPath, "browser.trx"));

        await RunRepositoryCommandAsync(
            request,
            [
                "restore",
                "ForgeTrust.AppSurface.slnx",
                "--configfile",
                "NuGet.package-gate.config",
                "/p:ContinuousIntegrationBuild=true",
            ],
            "dotnet restore",
            "repository",
            "restore",
            "restoring",
            RestoreTimeoutMilliseconds,
            cancellationToken,
            includeStandardOutputOnFailure: true);

        await RunRepositoryCommandAsync(
            request,
            [
                "build",
                "ForgeTrust.AppSurface.slnx",
                "--configuration",
                "Release",
                "--no-restore",
                $"/p:Version={request.PackageVersion}",
                $"/p:PackageVersion={request.PackageVersion}",
                $"/p:RepositoryCommit={request.SourceCommit ?? string.Empty}",
                "/p:ContinuousIntegrationBuild=true",
            ],
            "dotnet build",
            "repository",
            "build",
            "building",
            BuildTimeoutMilliseconds,
            cancellationToken,
            includeStandardOutputOnFailure: true);

        foreach (var entry in plan.Entries)
        {
            string? templateStageRoot = null;
            var packArguments = new List<string>
            {
                "pack", entry.ProjectPath, "--configuration", "Release", "--no-restore", "--no-build",
                "--output", request.ArtifactsOutputPath, $"/p:Version={request.PackageVersion}",
                $"/p:PackageVersion={request.PackageVersion}", $"/p:RepositoryCommit={request.SourceCommit ?? string.Empty}",
                "/p:ContinuousIntegrationBuild=true", $"/p:DeterministicTimestamp={CloudTasksPackageConsumerProof.DeterministicPackageTimestamp}"
            };
            try
            {
                if (string.Equals(entry.PackageId, DurableTemplateStaging.PackageId, StringComparison.OrdinalIgnoreCase))
                {
                    templateStageRoot = Path.Join(Path.GetTempPath(), "appsurface-template-stage-" + Guid.NewGuid().ToString("N"));
                    if (OperatingSystem.IsMacOS() && templateStageRoot.StartsWith("/var/", StringComparison.Ordinal)) templateStageRoot = "/private" + templateStageRoot;
                    if (OperatingSystem.IsMacOS() && templateStageRoot.StartsWith("/tmp/", StringComparison.Ordinal)) templateStageRoot = "/private" + templateStageRoot;
                    Directory.CreateDirectory(templateStageRoot);
                    var staged = DurableTemplateStaging.Stage(Path.Join(request.RepositoryRoot, DurableTemplateStaging.ContentPath),
                        Path.Join(templateStageRoot, "content"), request.PackageVersion);
                    packArguments.Add($"/p:TemplateContentRoot={staged}");
                }
                await RunRepositoryCommandAsync(
                request,
                packArguments,
                "dotnet pack",
                entry.ProjectPath,
                "pack",
                "packing",
                PackTimeoutMilliseconds,
                cancellationToken);
            }
            finally
            {
                if (templateStageRoot is not null)
                {
                    DurableTemplateStaging.RequireRegularPath(templateStageRoot);
                    Directory.Delete(templateStageRoot, recursive: true);
                }
            }

        }

        var report = _validator.Validate(
            plan,
            request.ArtifactsOutputPath,
            request.PackageVersion,
            request.RepositoryRoot,
            payloadInventory);
        var hasTailwindPackage = plan.Entries.Any(static entry => string.Equals(
            entry.PackageId,
            TailwindMainPackageId,
            StringComparison.OrdinalIgnoreCase));
        if (hasTailwindPackage)
        {
            DeleteFileIfPresent(tailwindProofReportPath);
            try
            {
                await RunTailwindPackedConsumerProofAsync(
                    request,
                    tailwindProofWorkDirectory,
                    tailwindProofReportPath,
                    cancellationToken);
            }
            catch (PackageIndexException ex)
            {
                await PublishTailwindProofFailureEvidenceAsync(
                    request,
                    report,
                    tailwindProofReportPath,
                    tailwindProofWorkDirectory,
                    ex,
                    cancellationToken);
                throw;
            }
        }
        var hasCloudTasksPackage = plan.Entries.Any(static entry => string.Equals(
            entry.PackageId,
            CloudTasksPackageId,
            StringComparison.OrdinalIgnoreCase));
        if (hasCloudTasksPackage)
        {
            try
            {
                await _cloudTasksProof(
                    new CloudTasksPackageConsumerProofRequest(
                        request.RepositoryRoot,
                        request.ArtifactsOutputPath,
                        request.PackageVersion,
                        request.Source,
                        request.SourceCommit,
                        request.CloudTasksBaselineRef),
                    report,
                    cancellationToken);
            }
            catch
            {
                DeleteArtifactManifest(request.ArtifactManifestPath);
                throw;
            }
        }
        var coverageProofReport = await _coverageProofWorkflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                request.RepositoryRoot,
                request.ArtifactsOutputPath,
                request.PackageVersion,
                request.CoverageProofWorkDirectory,
                request.Source),
            report,
            cancellationToken);
        CreateParentDirectoryIfPresent(request.CoverageProofReportPath);
        await File.WriteAllTextAsync(
            request.CoverageProofReportPath,
            CoverageCliConsumerProofReportRenderer.RenderMarkdown(coverageProofReport),
            cancellationToken);
        var coverageProofEvidencePath = Path.Join(
            Path.GetDirectoryName(request.CoverageProofReportPath)!,
            "coverage-cli-consumer-proof.evidence.json");
        await WriteCoverageProofEvidenceAsync(
            coverageProofEvidencePath,
            CoverageCliConsumerProofEvidenceRenderer.RenderJson(coverageProofReport),
            request.ArtifactsOutputPath,
            cancellationToken);

        var docsProofReport = await _docsProofWorkflow.RunAsync(
            new DocsPackageConsumerProofRequest(
                request.RepositoryRoot,
                request.ArtifactsOutputPath,
                request.PackageVersion,
                request.DocsProofWorkDirectory,
                request.Source),
            report,
            cancellationToken);
        CreateParentDirectoryIfPresent(request.DocsProofReportPath);
        await File.WriteAllTextAsync(
            request.DocsProofReportPath,
            DocsPackageConsumerProofReportRenderer.RenderMarkdown(docsProofReport),
            cancellationToken);

        CreateParentDirectoryIfPresent(request.ReportPath);
        await File.WriteAllTextAsync(
            request.ReportPath,
            PackageArtifactReportRenderer.RenderMarkdown(report, coverageProofReport, docsProofReport),
            cancellationToken);

        if (!coverageProofReport.Succeeded || !docsProofReport.Succeeded)
        {
            DeleteArtifactManifest(request.ArtifactManifestPath);
            var failedProofs = new List<string>();
            if (!coverageProofReport.Succeeded)
            {
                failedProofs.Add($"Coverage CLI consumer proof failed. Report: {request.CoverageProofReportPath}");
            }

            if (!docsProofReport.Succeeded)
            {
                failedProofs.Add($"Docs package consumer proof failed. Report: {request.DocsProofReportPath}");
            }

            throw new PackageIndexException(string.Join(" ", failedProofs));
        }

        if (plan.Entries.Any(entry => string.Equals(entry.PackageId, DurableTemplateStaging.PackageId, StringComparison.OrdinalIgnoreCase)))
        {
            var templateReceipt = await _templateProof(
                new DurableTemplateConsumerProofRequest(request.RepositoryRoot, request.ArtifactsOutputPath,
                    request.PackageVersion, Path.Join(request.ArtifactsOutputPath, "durable-template-consumer-proof.json"),
                    request.Source, request.SourceCommit, RunFirstWork: OperatingSystem.IsLinux()), report.Entries,
                cancellationToken);
            if (!templateReceipt.Succeeded)
            {
                DeleteArtifactManifest(request.ArtifactManifestPath);
                throw new PackageIndexException("Durable template installed-artifact proof failed; inspect the safe phase receipt and retry before publication.");
            }
        }

        if (plan.Entries.Any(entry => string.Equals(entry.PackageId, DocsLikeC4PackageId, StringComparison.OrdinalIgnoreCase)))
        {
            await RunDocsLikeC4PackedConsumerProofAsync(request, likeC4ProofReportPath, cancellationToken);
        }

        await _artifactManifestWriter.WriteAsync(
            report,
            request.ArtifactsOutputPath,
            request.ArtifactManifestPath,
            cancellationToken);

        if (producerIdentityCount == 4 && hasTailwindPackage)
        {
            try
            {
                var finalManifest = await new PackageArtifactManifestReader().ReadAsync(request.ArtifactManifestPath, cancellationToken);
                var tailwindResolvedClosure = TailwindProofSubjectService.ReadResolvedClosure(
                    Path.Join(tailwindProofWorkDirectory, "consumer", "obj", "project.assets.json"), finalManifest);
                var subject = await TailwindProofSubjectService.CreateAsync(
                    request.ArtifactsOutputPath,
                    request.ArtifactManifestPath,
                    request.RepositoryId!, request.ProducerRunId!, request.ProducerAttempt!, request.SourceCommit!,
                    tailwindResolvedClosure, cancellationToken);
                _ = await TailwindProofSubjectService.WriteAsync(subject, request.ArtifactsOutputPath, cancellationToken);
            }
            finally
            {
                TryDeleteProofWorkspace(tailwindProofWorkDirectory);
            }
        }
        else if (hasTailwindPackage)
        {
            TryDeleteProofWorkspace(tailwindProofWorkDirectory);
        }

        return report;
    }

    private static void ValidateRequest(PackageArtifactRequest request)
    {
        if (!Directory.Exists(request.RepositoryRoot))
        {
            throw new PackageIndexException($"Repository root '{request.RepositoryRoot}' does not exist.");
        }

        if (!File.Exists(request.ManifestPath))
        {
            throw new PackageIndexException(
                $"Manifest '{Path.GetRelativePath(request.RepositoryRoot, request.ManifestPath)}' does not exist.");
        }

        if (string.IsNullOrWhiteSpace(request.ArtifactsOutputPath))
        {
            throw new PackageIndexException("Package artifact output path must be provided.");
        }

        if (string.IsNullOrWhiteSpace(request.ReportPath))
        {
            throw new PackageIndexException("Package artifact report path must be provided.");
        }

        if (string.IsNullOrWhiteSpace(request.ArtifactManifestPath))
        {
            throw new PackageIndexException("Package artifact manifest path must be provided.");
        }

        if (string.IsNullOrWhiteSpace(request.CoverageProofWorkDirectory))
        {
            throw new PackageIndexException("Coverage CLI consumer proof work directory must be provided.");
        }

        if (string.IsNullOrWhiteSpace(request.CoverageProofReportPath))
        {
            throw new PackageIndexException("Coverage CLI consumer proof report path must be provided.");
        }

        if (string.IsNullOrWhiteSpace(request.DocsProofWorkDirectory))
        {
            throw new PackageIndexException("Docs package consumer proof work directory must be provided.");
        }

        if (string.IsNullOrWhiteSpace(request.DocsProofReportPath))
        {
            throw new PackageIndexException("Docs package consumer proof report path must be provided.");
        }

        if (string.IsNullOrWhiteSpace(request.Source))
        {
            throw new PackageIndexException("Package source must be provided.");
        }
    }

    private async Task RunRepositoryCommandAsync(
        PackageArtifactRequest request,
        IReadOnlyList<string> arguments,
        string operationName,
        string subject,
        string failureVerb,
        string timeoutDescription,
        int timeoutMilliseconds,
        CancellationToken cancellationToken,
        bool includeStandardOutputOnFailure = false)
    {
        await _commandRunner.RunAsync(
            new CommandRunRequest(
                "dotnet",
                arguments,
                request.RepositoryRoot,
                operationName,
                subject,
                failureVerb,
                timeoutDescription,
                timeoutMilliseconds,
                new Dictionary<string, string?>
                {
                    ["CI"] = "true",
                    ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                    ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1",
                    ["DOTNET_NOLOGO"] = "1",
                    ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
                },
                includeStandardOutputOnFailure),
            cancellationToken);
    }

    private async Task RunDocsLikeC4PackedConsumerProofAsync(
        PackageArtifactRequest request,
        string reportPath,
        CancellationToken cancellationToken)
    {
        var workspace = Directory.CreateTempSubdirectory("appsurface-likec4-consumer-").FullName;
        var browserReportPath = Path.ChangeExtension(reportPath, "browser.trx");
        var browserResultsDirectory = Path.GetDirectoryName(reportPath)
            ?? throw new PackageIndexException("LikeC4 browser proof report directory could not be determined.");
        try
        {
            await _commandRunner.RunAsync(
                new CommandRunRequest(
                    "bash",
                    [
                        "scripts/verify-docs-likec4-package-consumer.sh",
                        "--artifacts", request.ArtifactsOutputPath,
                        "--package-version", request.PackageVersion,
                        "--work-directory", workspace,
                        "--report-path", reportPath
                    ],
                    request.RepositoryRoot,
                    "LikeC4 packed consumer proof",
                    DocsLikeC4PackageId,
                    "verify",
                    "verifying the packed LikeC4 consumer",
                    300_000,
                    new Dictionary<string, string?> { ["CI"] = "true" },
                    IncludeStandardOutputOnFailure: true),
                cancellationToken);
            if (!File.Exists(reportPath))
            {
                throw new PackageIndexException($"LikeC4 packed consumer proof did not write its report: {reportPath}.");
            }

            try
            {
                await _commandRunner.RunAsync(
                    new CommandRunRequest(
                        "dotnet",
                        [
                            "test",
                            "Web/ForgeTrust.RazorWire.IntegrationTests/ForgeTrust.RazorWire.IntegrationTests.csproj",
                            "--configuration", "Release",
                            "--no-build",
                            "--no-restore",
                            "--filter", "FullyQualifiedName~AppSurfaceDocsLikeC4PackageConsumerPlaywrightTests",
                            "--logger", $"trx;LogFileName={Path.GetFileName(browserReportPath)}",
                            "--results-directory", browserResultsDirectory
                        ],
                        request.RepositoryRoot,
                        "LikeC4 packed consumer Playwright proof",
                        DocsLikeC4PackageId,
                        "verify",
                        "running the packaged live and static browser proof",
                        600_000,
                        new Dictionary<string, string?>
                        {
                            ["CI"] = "true",
                            ["APPSURFACE_DOCS_LIKEC4_CONSUMER_DIRECTORY"] = PathUtils.PathUnder(workspace, "consumer"),
                            ["APPSURFACE_DOCS_LIKEC4_EXPORT_DIRECTORY"] = PathUtils.PathUnder(workspace, "static-export")
                        },
                        IncludeStandardOutputOnFailure: true),
                    cancellationToken);

                RequireSinglePassingLikeC4BrowserTest(browserReportPath);
            }
            catch (PackageIndexException exception)
            {
                await File.AppendAllTextAsync(
                    reportPath,
                    $"\n## Packaged Playwright proof\n\nStatus: **failed**\n\nBrowser test results: `{browserReportPath}`\n\nCaptured failure: {exception.Message}\n",
                    cancellationToken);
                throw;
            }

            await File.AppendAllTextAsync(
                reportPath,
                $"\n## Packaged Playwright proof\n\nStatus: **passed**\n\nThe filtered package-consumer browser test reported exactly one passed test and zero skipped tests. The TRX result is retained at `{browserReportPath}`.\n",
                cancellationToken);
        }
        finally
        {
            TryDeleteProofWorkspace(workspace);
        }
    }

    private static void RequireSinglePassingLikeC4BrowserTest(string browserReportPath)
    {
        if (!File.Exists(browserReportPath))
        {
            throw new PackageIndexException(
                $"LikeC4 packed consumer Playwright proof did not write its TRX report: {browserReportPath}.");
        }

        XDocument results;
        try
        {
            results = XDocument.Load(browserReportPath);
        }
        catch (System.Xml.XmlException exception)
        {
            throw new PackageIndexException(
                $"LikeC4 packed consumer Playwright proof wrote invalid TRX results at {browserReportPath}: {exception.Message}");
        }

        var testResults = results.Descendants()
            .Where(element => element.Name.LocalName == "UnitTestResult")
            .ToArray();
        if (testResults.Length != 1
            || !string.Equals(
                testResults[0].Attribute("outcome")?.Value,
                "Passed",
                StringComparison.OrdinalIgnoreCase))
        {
            var outcomes = string.Join(", ", testResults.Select(result => result.Attribute("outcome")?.Value ?? "unknown"));
            throw new PackageIndexException(
                $"LikeC4 packed consumer Playwright proof must report exactly one passed test and zero skipped tests. Found {testResults.Length} result(s) with outcome(s): {outcomes}. TRX: {browserReportPath}.");
        }
    }

    private async Task RunTailwindPackedConsumerProofAsync(
        PackageArtifactRequest request,
        string proofWorkDirectory,
        string proofReportPath,
        CancellationToken cancellationToken)
    {
        PackageProofWorkDirectory.Prepare(
            proofWorkDirectory,
            request.RepositoryRoot,
            request.ArtifactsOutputPath);
        await _commandRunner.RunAsync(
            new CommandRunRequest(
                "bash",
                [
                    "scripts/verify-tailwind-package-consumer.sh",
                    "--artifacts",
                    request.ArtifactsOutputPath,
                    "--package-version",
                    request.PackageVersion,
                    "--work-directory",
                    proofWorkDirectory,
                    "--report-path",
                    proofReportPath
                ],
                request.RepositoryRoot,
                "Tailwind packed consumer proof",
                "ForgeTrust.AppSurface.Web.Tailwind",
                "verify",
                "verifying the packed Tailwind consumer",
                TailwindConsumerProofTimeoutMilliseconds,
                new Dictionary<string, string?>
                {
                    ["CI"] = "true",
                    ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                    ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1",
                    ["DOTNET_NOLOGO"] = "1",
                    ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
                }),
            cancellationToken);
    }

    private static async Task PublishTailwindProofFailureEvidenceAsync(
        PackageArtifactRequest request,
        PackageArtifactValidationReport report,
        string proofReportPath,
        string proofWorkDirectory,
        PackageIndexException exception,
        CancellationToken cancellationToken)
    {
        var failureDetails = FormatFailureDetails(exception.Message);
        CreateParentDirectoryIfPresent(proofReportPath);
        await File.WriteAllTextAsync(
            proofReportPath,
            $"# Tailwind packed-consumer proof\n\nStatus: **failed**\n\n## Captured failure\n\n{failureDetails}",
            cancellationToken);

        CreateParentDirectoryIfPresent(request.ReportPath);
        await File.WriteAllTextAsync(
            request.ReportPath,
            $"{PackageArtifactReportRenderer.RenderMarkdown(report)}\n## Tailwind packed-consumer proof\n\nStatus: **failed**\n\nProof report: `{proofReportPath}`\n\nWorkspace retained for investigation: `{proofWorkDirectory}`\n\n## Captured failure\n\n{failureDetails}",
            cancellationToken);
    }

    private static string FormatFailureDetails(string details)
    {
        return string.Join(
            Environment.NewLine,
            details.Split(Environment.NewLine, StringSplitOptions.None).Select(static line => $"    {line}"));
    }

    private static void CleanPackageArtifacts(string artifactsOutputPath)
    {
        foreach (var packagePath in Directory.EnumerateFiles(artifactsOutputPath, "*.nupkg", SearchOption.TopDirectoryOnly))
        {
            File.Delete(packagePath);
        }

        foreach (var symbolPackagePath in Directory.EnumerateFiles(artifactsOutputPath, "*.snupkg", SearchOption.TopDirectoryOnly))
        {
            File.Delete(symbolPackagePath);
        }
    }

    private static void TryDeleteProofWorkspace(string proofWorkDirectory)
    {
        TryDeleteProofWorkspace(
            proofWorkDirectory,
            Directory.Exists,
            static directory => Directory.Delete(directory, recursive: true));
    }

    /// <summary>
    /// Deletes a temporary proof workspace and tolerates cleanup failures after proof evidence has been published.
    /// </summary>
    /// <param name="proofWorkDirectory">Temporary workspace to delete.</param>
    /// <param name="directoryExists">Directory existence probe.</param>
    /// <param name="deleteDirectory">Recursive directory deletion operation.</param>
    internal static void TryDeleteProofWorkspace(
        string proofWorkDirectory,
        Func<string, bool> directoryExists,
        Action<string> deleteDirectory)
    {
        try
        {
            if (directoryExists(proofWorkDirectory))
            {
                deleteDirectory(proofWorkDirectory);
            }
        }
        catch (IOException)
        {
            // A temporary proof workspace never participates in the uploaded package artifact.
        }
        catch (UnauthorizedAccessException)
        {
            // A temporary proof workspace never participates in the uploaded package artifact.
        }
    }

    private static void DeleteArtifactManifest(string artifactManifestPath)
    {
        DeleteFileIfPresent(artifactManifestPath);
    }

    private static void DeleteFileIfPresent(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void CreateParentDirectoryIfPresent(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    /// <summary>
    /// Atomically publishes scrubbed coverage proof evidence without following an existing symbolic-link destination.
    /// </summary>
    /// <param name="evidencePath">Final evidence path below the trusted artifact output directory.</param>
    /// <param name="contents">Already-scrubbed JSON payload.</param>
    /// <param name="trustedRootDirectory">Regular artifact output directory that bounds every evidence directory component.</param>
    /// <param name="cancellationToken">Cancellation token for temporary-file creation.</param>
    /// <param name="temporaryFileCreated">
    /// Optional narrow test seam invoked after the temporary file is closed and before the destination is replaced.
    /// </param>
    /// <returns>A task that completes after the temporary file has replaced a regular destination.</returns>
    internal static async Task WriteCoverageProofEvidenceAsync(
        string evidencePath,
        string contents,
        string trustedRootDirectory,
        CancellationToken cancellationToken,
        Action<string>? temporaryFileCreated = null)
    {
        var parentDirectory = Path.GetDirectoryName(evidencePath);
        if (string.IsNullOrWhiteSpace(parentDirectory))
        {
            throw new PackageIndexException("Coverage proof evidence path does not have a parent directory.");
        }
        EnsureRegularDirectoryChain(trustedRootDirectory, parentDirectory);
        EnsureRegularOrAbsentFile(evidencePath);
        var temporaryPath = Path.Join(parentDirectory, $".{Path.GetFileName(evidencePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new System.IO.FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                options: FileOptions.Asynchronous))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(contents), cancellationToken);
            }

            temporaryFileCreated?.Invoke(temporaryPath);
            cancellationToken.ThrowIfCancellationRequested();
            EnsureRegularDirectoryChain(trustedRootDirectory, parentDirectory);
            EnsureRegularOrAbsentFile(evidencePath);
            File.Move(temporaryPath, evidencePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static void EnsureRegularDirectoryChain(string trustedRootDirectory, string directoryPath)
    {
        var root = new DirectoryInfo(Path.GetFullPath(trustedRootDirectory));
        if (!root.Exists || root.LinkTarget is not null)
        {
            throw new PackageIndexException($"Coverage proof evidence root '{root.FullName}' must be a regular existing directory.");
        }

        var relative = Path.GetRelativePath(root.FullName, Path.GetFullPath(directoryPath));
        if (Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new PackageIndexException($"Coverage proof evidence directory '{directoryPath}' must be contained by artifact output '{root.FullName}'.");
        }

        var current = root;
        foreach (var component in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = new DirectoryInfo(Path.Join(current.FullName, component));
            if (!current.Exists || current.LinkTarget is not null)
            {
                throw new PackageIndexException($"Coverage proof evidence directory '{current.FullName}' must be a regular existing directory.");
            }
        }
    }

    private static void EnsureRegularOrAbsentFile(string path)
    {
        if (Directory.Exists(path))
        {
            throw new PackageIndexException(
                $"Coverage proof evidence destination '{path}' must be a regular file or absent; a directory already exists at that path.");
        }

        var file = new FileInfo(path);
        if (file.LinkTarget is not null)
        {
            throw new PackageIndexException($"Coverage proof evidence destination '{path}' must not be a symbolic link.");
        }
    }
}

/// <summary>
/// Request for package artifact packing and validation.
/// </summary>
/// <param name="RepositoryRoot">Absolute repository root.</param>
/// <param name="ManifestPath">Absolute package manifest path.</param>
/// <param name="ArtifactsOutputPath">Directory that receives produced <c>.nupkg</c> artifacts.</param>
/// <param name="ReportPath">Markdown validation report path.</param>
/// <param name="PackageVersion">Exact stable or prerelease package version to pack and validate. SemVer build metadata such as <c>1.2.3+sha</c> is rejected because NuGet strips it from package identity.</param>
/// <param name="ArtifactManifestPath">Machine-readable validation manifest path for the publish workflow.</param>
/// <param name="CoverageProofWorkDirectory">Isolated work directory for the packaged coverage CLI consumer proof.</param>
/// <param name="CoverageProofReportPath">Standalone markdown report path for the packaged coverage CLI consumer proof.</param>
/// <param name="DocsProofWorkDirectory">Isolated work directory for the packed Docs consumer proof.</param>
/// <param name="DocsProofReportPath">Standalone markdown report path for the packed Docs consumer proof.</param>
/// <param name="Source">NuGet source used for third-party dependencies while first-party packages map to local artifacts.</param>
/// <param name="RepositoryId">Optional trusted numeric repository identity used to create release producer evidence.</param>
/// <param name="ProducerRunId">Optional trusted workflow run ID used to create release producer evidence.</param>
/// <param name="ProducerAttempt">Optional trusted producer attempt used to create release producer evidence.</param>
/// <param name="SourceCommit">Optional full source commit bound to the release producer evidence.</param>
/// <param name="CloudTasksBaselineRef">Optional historical acceptance target ref; the unique merge-base with the candidate is required. Omitted uses the candidate source snapshot.</param>
internal sealed record PackageArtifactRequest(
    string RepositoryRoot,
    string ManifestPath,
    string ArtifactsOutputPath,
    string ReportPath,
    string PackageVersion,
    string ArtifactManifestPath,
    string CoverageProofWorkDirectory,
    string CoverageProofReportPath,
    string DocsProofWorkDirectory,
    string DocsProofReportPath,
    string Source,
    string? RepositoryId = null,
    string? ProducerRunId = null,
    string? ProducerAttempt = null,
    string? SourceCommit = null,
    string? CloudTasksBaselineRef = null);
