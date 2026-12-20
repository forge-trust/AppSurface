using System.Xml.Linq;
using ForgeTrust.AppSurface.RepositoryTooling;

namespace ForgeTrust.AppSurface.PackageIndex;

/// <summary>Owns the installed LikeC4 consumer build, browser verification, and retained proof reports.</summary>
internal sealed class DocsLikeC4PackageConsumerProof
{
    /// <summary>Identifies the optional integration package that requires this proof.</summary>
    internal const string PackageId = "ForgeTrust.AppSurface.Docs.LikeC4";

    private readonly ICommandRunner _commandRunner;
    private readonly string _reportPath;
    private readonly string _browserReportPath;

    /// <summary>Creates a proof with report paths alongside the base Docs consumer proof.</summary>
    /// <param name="commandRunner">Runner for the packaged consumer script and browser test.</param>
    /// <param name="docsProofReportPath">Markdown report path for the base Docs package proof.</param>
    internal DocsLikeC4PackageConsumerProof(ICommandRunner commandRunner, string docsProofReportPath)
    {
        _commandRunner = commandRunner;
        _reportPath = Path.ChangeExtension(docsProofReportPath, "likec4.md");
        _browserReportPath = Path.ChangeExtension(_reportPath, "browser.trx");
    }

    /// <summary>Clears previous reports before packaging so a skipped or failed run cannot retain stale proof.</summary>
    internal void ResetReports()
    {
        if (File.Exists(_reportPath))
        {
            File.Delete(_reportPath);
        }

        if (File.Exists(_browserReportPath))
        {
            File.Delete(_browserReportPath);
        }
    }

    /// <summary>Verifies the exact packed LikeC4 consumer before the package manifest is written.</summary>
    /// <remarks>
    /// The script has a 20-minute process deadline, planned as 10 minutes for cold restores, builds, and tool setup,
    /// 5 minutes for the nested export startup and handoff allowance, and 5 minutes for export crawling, verification,
    /// and report writing. If a failed browser proof cannot append its status because of an I/O or access error, the
    /// browser failure remains primary. A passing browser proof still requires its success status to be written.
    /// </remarks>
    /// <param name="repositoryRoot">Checkout containing the proof script and browser test.</param>
    /// <param name="artifactsDirectory">Directory containing the validated package artifacts.</param>
    /// <param name="packageVersion">Exact package version to install in the isolated consumer.</param>
    /// <param name="cancellationToken">Cancellation propagated to child commands and report writes.</param>
    internal async Task RunAsync(
        string repositoryRoot,
        string artifactsDirectory,
        string packageVersion,
        CancellationToken cancellationToken)
    {
        var browserResultsDirectory = Path.GetDirectoryName(_reportPath)
            ?? throw new PackageIndexException("LikeC4 browser proof report directory could not be determined.");
        var workspace = Directory.CreateTempSubdirectory("appsurface-likec4-consumer-").FullName;
        try
        {
            await _commandRunner.RunAsync(
                new CommandRunRequest(
                    "bash",
                    [
                        "scripts/verify-docs-likec4-package-consumer.sh",
                        "--artifacts", artifactsDirectory,
                        "--package-version", packageVersion,
                        "--work-directory", workspace,
                        "--report-path", _reportPath
                    ],
                    repositoryRoot,
                    "LikeC4 packed consumer proof",
                    PackageId,
                    "verify",
                    "verifying the packed LikeC4 consumer",
                    20 * 60 * 1_000,
                    new Dictionary<string, string?> { ["CI"] = "true" },
                    IncludeStandardOutputOnFailure: true),
                cancellationToken);
            if (!File.Exists(_reportPath))
            {
                throw new PackageIndexException($"LikeC4 packed consumer proof did not write its report: {_reportPath}.");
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
                            "--logger", $"trx;LogFileName={Path.GetFileName(_browserReportPath)}",
                            "--results-directory", browserResultsDirectory
                        ],
                        repositoryRoot,
                        "LikeC4 packed consumer Playwright proof",
                        PackageId,
                        "verify",
                        "running the packaged live and static browser proof",
                        600_000,
                        new Dictionary<string, string?>
                        {
                            ["CI"] = "true",
                            ["APPSURFACE_DOCS_LIKEC4_PROOF_DIRECTORY"] = workspace
                        },
                        IncludeStandardOutputOnFailure: true),
                    cancellationToken);

                RequireSinglePassingLikeC4BrowserTest(_browserReportPath);
            }
            catch (PackageIndexException exception)
            {
                try
                {
                    await File.AppendAllTextAsync(
                        _reportPath,
                        $"\n## Packaged Playwright proof\n\nStatus: **failed**\n\nBrowser test results: `{_browserReportPath}`\n\nCaptured failure: {exception.Message}\n",
                        cancellationToken);
                }
                catch (Exception reportException) when (reportException is IOException or UnauthorizedAccessException)
                {
                    // Preserve the browser diagnostic when the optional failure-status append cannot be written.
                }

                throw;
            }

            await File.AppendAllTextAsync(
                _reportPath,
                $"\n## Packaged Playwright proof\n\nStatus: **passed**\n\nThe filtered package-consumer browser test reported exactly one passed test and zero skipped tests. The TRX result is retained at `{_browserReportPath}`.\n",
                cancellationToken);
        }
        finally
        {
            PackageProofWorkDirectory.TryDelete(workspace);
        }
    }

    /// <summary>Requires the retained browser TRX to contain exactly one passing test result.</summary>
    /// <param name="browserReportPath">Path to the TRX written by the filtered LikeC4 browser test.</param>
    /// <exception cref="PackageIndexException">
    /// The report is missing, contains malformed XML, or has anything other than one result with a passed outcome.
    /// Outcome comparison is case insensitive.
    /// </exception>
    internal static void RequireSinglePassingLikeC4BrowserTest(string browserReportPath)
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
}
