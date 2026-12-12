using System.Text.Json;
using CliFx.Binding;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Snapshots the changed paths in a CI event for repository policy.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("collect", Description = "Collect changed paths from a GitHub event for plan.")]
internal sealed partial class CollectCommand(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the checkout containing the event commits.</summary>
    [CommandOption("repository", Description = "Repository checkout.")]
    public required string Repository { get; set; }

    /// <summary>Gets or sets the event payload.</summary>
    [CommandOption("event-file", Description = "GitHub event JSON.")]
    public required string EventFile { get; set; }

    /// <summary>Gets or sets the event name.</summary>
    [CommandOption("event-name", Description = "Event name: pull_request, push or workflow_dispatch.")]
    public required string EventName { get; set; }

    /// <summary>Gets or sets the workflow commit.</summary>
    [CommandOption("workflow-sha", Description = "Workflow commit used when the event has no usable head.")]
    public string? WorkflowSha { get; set; }

    /// <summary>Gets or sets the fresh collection directory.</summary>
    [CommandOption("output", Description = "Fresh collection directory.")]
    public required string Output { get; set; }

    /// <inheritdoc />
    protected override async Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        var output = ValidationInputs.FreshOutput(ValidationInputs.Required(Output, "--output"));
        var changes = await new RepositoryGitChanges().CollectEventAsync(
            Path.GetFullPath(ValidationInputs.Required(Repository, "--repository")),
            ValidationInputs.Required(EventFile, "--event-file"), ValidationInputs.Required(EventName, "--event-name"),
            WorkflowSha, cancellationToken);
        Directory.CreateDirectory(output);
        await File.WriteAllBytesAsync(PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ChangedPathsFileName),
            EvidenceCanonicalJson.Serialize(changes.Paths), cancellationToken);
        await File.WriteAllTextAsync(PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.SourceStateFileName),
            JsonSerializer.Serialize(changes, Program.JsonOptions), cancellationToken);
        console.Output.WriteLine($"Collected {changes.Paths.Count} changed paths at {changes.HeadCommit}.");
        return 0;
    }
}

/// <summary>Collects solution coverage without making an acceptance claim.</summary>
/// <param name="invocation">Current invocation state.</param>
/// <param name="collector">Collection boundary.</param>
[Command("collect-coverage", Description = "Collect solution coverage for a later run. This never closes coverage obligations.")]
internal sealed partial class CollectCoverageCommand(EvidenceValidationInvocation invocation, CoverageCollector collector)
    : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the checkout under validation.</summary>
    [CommandOption("repository", Description = "Repository checkout.")]
    public required string Repository { get; set; }

    /// <summary>Gets or sets the fresh collection directory.</summary>
    [CommandOption("output", Description = "Fresh collection directory.")]
    public required string Output { get; set; }

    /// <summary>Gets or sets the SDK host.</summary>
    [CommandOption("dotnet", Description = "Absolute .NET host.")]
    public required string Dotnet { get; set; }

    /// <summary>Gets or sets the installed coverage CLI.</summary>
    [CommandOption("coverage-cli", Description = "Absolute installed appsurface executable. Defaults to the source CLI.")]
    public string? CoverageCli { get; set; }

    /// <summary>Gets or sets the workflow attempt that planned this evidence.</summary>
    [CommandOption("evidence-attempt", Converter = typeof(EvidenceAttemptConverter), Description = "Workflow attempt that planned this evidence. Defaults to GITHUB_RUN_ATTEMPT; use the same value for collect-coverage and run.")]
    public int? EvidenceAttempt { get; set; }

    /// <summary>Gets or sets prior scheduling timings.</summary>
    [CommandOption("coverage-schedule-timings", Description = "Prior timings used only to order coverage projects.")]
    public string? CoverageScheduleTimings { get; set; }

    /// <inheritdoc />
    protected override async Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        var settings = new RepositoryCheckSettings(Path.GetFullPath(ValidationInputs.Required(Repository, "--repository")),
            ValidationInputs.Required(Dotnet, "--dotnet"), Path.GetFullPath(ValidationInputs.Required(Output, "--output")))
        {
            CoverageCliPath = ValidationInputs.InstalledCoverageCli(CoverageCli),
            EvidenceAttempt = EvidenceAttempt,
            CoverageScheduleTimingsPath = CoverageScheduleTimings is { } timings ? Path.GetFullPath(timings) : null,
        };
        await collector(settings, cancellationToken);
        console.Output.WriteLine("Solution coverage collected; final gate verification is still required.");
        return 0;
    }
}

/// <summary>Binds one native coverage report to its source and workflow identity.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("capture-native", Description = "Bind a native coverage report to an unchanged checkout and workflow run.")]
internal sealed partial class CaptureNativeCommand(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the unchanged checkout.</summary>
    [CommandOption("repository", Description = "Unchanged repository checkout.")]
    public required string Repository { get; set; }

    /// <summary>Gets or sets the normalized report.</summary>
    [CommandOption("report", Description = "Normalized Cobertura report.")]
    public required string Report { get; set; }

    /// <summary>Gets or sets the original collector report.</summary>
    [CommandOption("raw-report", Description = "Original collector report.")]
    public required string RawReport { get; set; }

    /// <summary>Gets or sets the fresh capture directory.</summary>
    [CommandOption("output", Description = "Fresh capture directory.")]
    public required string Output { get; set; }

    /// <summary>Gets or sets the SDK host.</summary>
    [CommandOption("dotnet", Description = "Absolute .NET host.")]
    public required string Dotnet { get; set; }

    /// <inheritdoc />
    protected override async Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        var repository = Path.GetFullPath(ValidationInputs.Required(Repository, "--repository"));
        var head = await RepositoryGitChanges.ReadIdentityAsync(repository, cancellationToken, "rev-parse", "HEAD");
        var tree = await RepositoryGitChanges.ReadIdentityAsync(repository, cancellationToken, "rev-parse", "HEAD^{tree}");
        var clean = await new RepositoryGitChanges().CollectLocalAsync(repository, head, cancellationToken);
        ValidationProof.Require(clean.Paths.Count == 0, "native capture requires an unchanged checkout");
        var dotnet = ValidationInputs.Required(Dotnet, "--dotnet");
        var sdk = await new EvidenceCommandRunner().RunAsync(new EvidenceCommandRequest(dotnet, ["--version"], repository, TimeSpan.FromSeconds(30)), cancellationToken);
        ValidationProof.Require(sdk.ExitCode == 0 && !sdk.OutputTruncated, "native capture SDK identity");
        var expected = System.Xml.Linq.XDocument.Load(PathUtils.PathUnder(repository, "ForgeTrust.AppSurface.slnx"))
            .Descendants("Project").Select(project => project.Attribute("Path")?.Value)
            .Where(path => path is not null && (path.EndsWith(".Tests.csproj", StringComparison.Ordinal) || path.EndsWith(".IntegrationTests.csproj", StringComparison.Ordinal)))
            .Select(path => path!.Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
        var run = new[] { "GITHUB_REPOSITORY", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT" }
            .ToDictionary(key => key, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
        await EvidenceCoverageFanIn.CaptureAsync(new EvidenceCoverageCaptureRequest(repository,
            Path.GetFullPath(ValidationInputs.Required(Output, "--output")), Path.GetFullPath(ValidationInputs.Required(Report, "--report")),
            Path.GetFullPath(ValidationInputs.Required(RawReport, "--raw-report")), null, "native", head, tree, sdk.StandardOutput.Trim(), "Release", run,
            OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "Darwin" : "Linux", expected), cancellationToken);
        return 0;
    }
}
