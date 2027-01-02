using System.Text;
using System.Text.Json;
using CliFx.Binding;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Coverage.NativeInventory;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Snapshots the changed paths in a CI event for repository policy.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("collect", Description = "Collect changed paths from a GitHub event for plan.")]
internal sealed partial class CollectCommand(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the checkout containing the event commits.</summary>
    [CommandOption("repository", Validators = [typeof(NonblankOptionValidator)], Description = "Repository checkout.")]
    public required string Repository { get; set; }

    /// <summary>Gets or sets the event payload.</summary>
    [CommandOption("event-file", Validators = [typeof(NonblankOptionValidator)], Description = "GitHub event JSON.")]
    public required string EventFile { get; set; }

    /// <summary>Gets or sets the event name.</summary>
    [CommandOption("event-name", Validators = [typeof(NonblankOptionValidator)], Description = "Event name: pull_request, push or workflow_dispatch.")]
    public required string EventName { get; set; }

    /// <summary>Gets or sets the workflow commit.</summary>
    [CommandOption("workflow-sha", Validators = [typeof(NonblankOptionValidator)], Description = "Workflow commit used when the event has no usable head.")]
    public string? WorkflowSha { get; set; }

    /// <summary>Gets or sets the fresh collection directory.</summary>
    [CommandOption("output", Validators = [typeof(NonblankOptionValidator)], Description = "Fresh collection directory.")]
    public required string Output { get; set; }

    /// <inheritdoc />
    protected override async Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        var output = ValidationInputs.FreshOutput(Output);
        var workflowSha = WorkflowSha is null ? null : ValidationInputs.FullCommit(WorkflowSha, "--workflow-sha");
        var changes = await new RepositoryGitChanges().CollectEventAsync(
            Path.GetFullPath(Repository),
            EventFile, ValidationInputs.EventName(EventName),
            workflowSha, cancellationToken);
        Directory.CreateDirectory(output);
        await File.WriteAllBytesAsync(PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ChangedPathsFileName),
            EvidenceCanonicalJson.Serialize(changes.Paths), cancellationToken);
        await File.WriteAllTextAsync(PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.SourceStateFileName),
            JsonSerializer.Serialize(changes, Program.JsonOptions), cancellationToken);
        console.Output.WriteLine($"Collected {changes.Paths.Count} changed paths at {changes.HeadCommit}.");
        if (EventName == "pull_request")
            console.Output.WriteLine($"PR target {changes.ComparisonCommit}, merge base {changes.BaseCommit}.");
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
    [CommandOption("repository", Validators = [typeof(NonblankOptionValidator)], Description = "Repository checkout.")]
    public required string Repository { get; set; }

    /// <summary>Gets or sets the fresh collection directory.</summary>
    [CommandOption("output", Validators = [typeof(NonblankOptionValidator)], Description = "Fresh collection directory.")]
    public required string Output { get; set; }

    /// <summary>Gets or sets the SDK host.</summary>
    [CommandOption("dotnet", Validators = [typeof(NonblankOptionValidator)], Description = "Absolute .NET host.")]
    public required string Dotnet { get; set; }

    /// <summary>Gets or sets the installed coverage CLI.</summary>
    [CommandOption("coverage-cli", Validators = [typeof(NonblankOptionValidator)], Description = "Absolute installed appsurface executable. Defaults to the source CLI.")]
    public string? CoverageCli { get; set; }

    /// <summary>Gets or sets the commit whose Release solution build was verified before collection.</summary>
    [CommandOption("built-release-commit", Validators = [typeof(NonblankOptionValidator)], Description = "Full lowercase SHA-1 of the verified Release solution build. Requires --coverage-cli.")]
    public string? BuiltReleaseCommit { get; set; }

    /// <summary>Gets or sets the protected Observation replay directory for this collection attempt.</summary>
    [CommandOption("observation-coverage-directory", Validators = [typeof(NonblankOptionValidator)], Description = "Absolute directory of same-attempt Observation coverage. Requires --coverage-cli.")]
    public string? ObservationCoverageDirectory { get; set; }

    /// <summary>Gets or sets the workflow attempt that planned this evidence.</summary>
    [CommandOption("evidence-attempt", Converter = typeof(EvidenceAttemptConverter), Description = "Workflow attempt that planned this evidence. Defaults to GITHUB_RUN_ATTEMPT; use the same value for collect-coverage and run.")]
    public int? EvidenceAttempt { get; set; }

    /// <summary>Gets or sets prior scheduling timings.</summary>
    [CommandOption("coverage-schedule-timings", Validators = [typeof(NonblankOptionValidator)], Description = "Prior timings used only to order coverage projects.")]
    public string? CoverageScheduleTimings { get; set; }

    /// <summary>Gets or sets whether to include both Keycloak ARM64 lanes in the coverage policy.</summary>
    [CommandOption("include-keycloak-native", Converter = typeof(IncludeKeycloakNativeConverter),
        Description = "Include the Keycloak ARM64 lanes. Requires an explicit true value.")]
    public bool IncludeKeycloakNative { get; set; }

    /// <inheritdoc />
    protected override async Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        var cli = ValidationInputs.InstalledCoverageCli(CoverageCli);
        if (BuiltReleaseCommit is { } builtCommit)
        {
            if (!SolutionCoverageProducer.IsRepositoryCommit(builtCommit))
                throw new ValidationUsageException("--built-release-commit must be a full lowercase SHA-1 commit.");
            if (cli is null)
                throw new ValidationUsageException("--built-release-commit requires --coverage-cli with the installed candidate executable.");
        }
        if (ObservationCoverageDirectory is { } directory)
        {
            if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
                throw new ValidationUsageException("--observation-coverage-directory must be an existing absolute directory.");
            if (cli is null)
                throw new ValidationUsageException("--observation-coverage-directory requires --coverage-cli with the installed candidate executable.");
        }
        var settings = new RepositoryCheckSettings(Path.GetFullPath(Repository),
            DotnetHost.Resolve(Dotnet),
            ValidationInputs.FreshOutput(Output))
        {
            CoverageCliPath = cli,
            BuiltReleaseCommit = BuiltReleaseCommit,
            IncludeKeycloakNativeCoverage = IncludeKeycloakNative,
            ObservationCoverageDirectory = ValidationInputs.OptionalPath(ObservationCoverageDirectory, "--observation-coverage-directory"),
            EvidenceAttempt = EvidenceAttempt,
            CoverageScheduleTimingsPath = ValidationInputs.OptionalPath(CoverageScheduleTimings, "--coverage-schedule-timings"),
        };
        await collector(settings, cancellationToken);
        console.Output.WriteLine("Solution coverage collected; final gate verification is still required.");
        return 0;
    }
}

/// <summary>Writes the exact native producer matrix and evidence settings for CI.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("native-coverage-inventory", Description = "Write the native coverage producer matrix and evidence settings.")]
internal sealed partial class NativeCoverageInventoryCommand(EvidenceValidationInvocation invocation)
    : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets whether to include both Keycloak ARM64 lanes in the coverage policy.</summary>
    [CommandOption("include-keycloak-native", Converter = typeof(IncludeKeycloakNativeConverter),
        Description = "Include the Keycloak ARM64 lanes. Requires an explicit true value.")]
    public bool IncludeKeycloakNative { get; set; }

    /// <inheritdoc />
    protected override Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        console.Output.WriteLine(Encoding.UTF8.GetString(
            NativeCoverageProducerInventory.SerializeWorkflowInventory(IncludeKeycloakNative)));
        return Task.FromResult(0);
    }
}

/// <summary>Binds one native coverage report to its source and workflow identity.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("capture-native", Description = "Bind a native coverage report to an unchanged checkout and workflow run.")]
internal sealed partial class CaptureNativeCommand(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the unchanged checkout.</summary>
    [CommandOption("repository", Validators = [typeof(NonblankOptionValidator)], Description = "Unchanged repository checkout.")]
    public required string Repository { get; set; }

    /// <summary>Gets or sets the normalized report.</summary>
    [CommandOption("report", Validators = [typeof(NonblankOptionValidator)], Description = "Normalized Cobertura report.")]
    public required string Report { get; set; }

    /// <summary>Gets or sets the original collector report.</summary>
    [CommandOption("raw-report", Validators = [typeof(NonblankOptionValidator)], Description = "Original collector report.")]
    public required string RawReport { get; set; }

    /// <summary>Gets or sets the fresh capture directory.</summary>
    [CommandOption("output", Validators = [typeof(NonblankOptionValidator)], Description = "Fresh capture directory.")]
    public required string Output { get; set; }

    /// <summary>Gets or sets the SDK host.</summary>
    [CommandOption("dotnet", Validators = [typeof(NonblankOptionValidator)], Description = "Absolute .NET host.")]
    public required string Dotnet { get; set; }

    /// <inheritdoc />
    protected override async Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        var repository = Path.GetFullPath(Repository);
        var dotnet = DotnetHost.Resolve(Dotnet);
        var output = ValidationInputs.FreshOutput(Output);
        var head = await RepositoryGitChanges.ReadIdentityAsync(repository, cancellationToken, "rev-parse", "HEAD");
        var tree = await RepositoryGitChanges.ReadIdentityAsync(repository, cancellationToken, "rev-parse", "HEAD^{tree}");
        var clean = await new RepositoryGitChanges().CollectLocalAsync(repository, head, cancellationToken);
        ValidationProof.Require(clean.Paths.Count == 0, "native capture requires an unchanged checkout");
        var sdk = await new EvidenceCommandRunner().RunAsync(new EvidenceCommandRequest(dotnet, ["--version"], repository, TimeSpan.FromSeconds(30)), cancellationToken);
        ValidationProof.Require(sdk.ExitCode == 0 && !sdk.OutputTruncated, "native capture SDK identity");
        var expected = RepositorySolution.ReadTestProjects(repository).ToHashSet(StringComparer.Ordinal);
        var run = new[] { "GITHUB_REPOSITORY", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT" }
            .ToDictionary(key => key, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
        await EvidenceCoverageFanIn.CaptureAsync(new EvidenceCoverageCaptureRequest(repository,
            output, Path.GetFullPath(Report),
            Path.GetFullPath(RawReport), null, "native", head, tree, sdk.StandardOutput.Trim(), "Release", run,
            OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "Darwin" : "Linux", expected), cancellationToken);
        return 0;
    }
}
