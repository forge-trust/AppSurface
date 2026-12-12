using CliFx.Binding;
using CliFx.Infrastructure;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Runs fixed package journeys outside repository policy.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("package-recipe", Description = "Run the fixed package journeys and write a receipt with no EvidenceHost claim.")]
internal sealed partial class PackageRecipeCommand(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the candidate package.</summary>
    [CommandOption("package", Validators = [typeof(NonblankOptionValidator)], Description = "Candidate CLI package.")]
    public required string Package { get; set; }

    /// <summary>Gets or sets the candidate version.</summary>
    [CommandOption("version", Validators = [typeof(NonblankOptionValidator)], Description = "Exact candidate package version.")]
    public required string PackageVersion { get; set; }

    /// <summary>Gets or sets the candidate source commit.</summary>
    [CommandOption("source-commit", Validators = [typeof(NonblankOptionValidator)], Description = "Source commit recorded in the candidate package.")]
    public required string SourceCommit { get; set; }

    /// <summary>Gets or sets the SDK host.</summary>
    [CommandOption("dotnet", Validators = [typeof(NonblankOptionValidator)], Description = "Absolute .NET host used by every journey.")]
    public required string Dotnet { get; set; }

    /// <summary>Gets or sets the fresh evidence directory.</summary>
    [CommandOption("output", Validators = [typeof(NonblankOptionValidator)], Description = "Fresh caller-owned evidence directory.")]
    public required string Output { get; set; }

    /// <summary>Gets or sets the checkout containing the validation suite.</summary>
    [CommandOption("repository", Validators = [typeof(NonblankOptionValidator)], Description = "Repository checkout. Defaults to the current directory.")]
    public string? Repository { get; set; }

    /// <summary>Gets or sets the scratch parent.</summary>
    [CommandOption("scratch-parent", Validators = [typeof(NonblankOptionValidator)], Description = "Existing parent for owned scratch. Defaults to the platform temporary directory.")]
    public string? ScratchParent { get; set; }

    /// <summary>Gets or sets the selected journeys.</summary>
    [CommandOption("mode", Validators = [typeof(NonblankOptionValidator)], Description = "Journeys to run: all, storage or consumer.")]
    public string Mode { get; set; } = "all";

    /// <summary>Gets or sets an external consumer profile.</summary>
    [CommandOption("consumer-profile", Validators = [typeof(NonblankOptionValidator)], Description = "Consumer profile JSON. Defaults to the checked-in fixture.")]
    public string? ConsumerProfile { get; set; }

    /// <summary>Gets or sets a trusted fan-in request.</summary>
    [CommandOption("fan-in-request", Validators = [typeof(NonblankOptionValidator)], Description = "Trusted native coverage fan-in request JSON.")]
    public string? FanInRequest { get; set; }

    /// <summary>Gets or sets the scratch budget.</summary>
    [CommandOption("maximum-scratch-bytes", Converter = typeof(ByteLimitConverter), Description = "Scratch budget for each producer. Defaults to 2 GiB.")]
    public long MaximumScratchBytes { get; set; } = PackageRecipeWorkflow.DefaultMaximumScratchBytes;

    /// <summary>Gets or sets the free-space floor.</summary>
    [CommandOption("minimum-free-bytes", Converter = typeof(ByteLimitConverter), Description = "Free-space floor. Defaults to 1 GiB.")]
    public long MinimumFreeBytes { get; set; } = PackageRecipeWorkflow.DefaultMinimumFreeBytes;

    /// <inheritdoc />
    protected override Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        if (MaximumScratchBytes == 0) throw new ValidationUsageException("--maximum-scratch-bytes must be greater than zero.");
        return PackageRecipeWorkflow.RunAsync(new PackageRecipeWorkflow.Request(
            Package, ValidationInputs.CandidateVersion(PackageVersion),
            ValidationInputs.CandidateCommit(SourceCommit), Dotnet, Output)
        {
            Repository = Repository,
            ScratchParent = ScratchParent,
            Mode = Mode,
            ConsumerProfilePath = ConsumerProfile,
            FanInRequestPath = FanInRequest,
            MaximumScratchBytes = MaximumScratchBytes,
            MinimumFreeBytes = MinimumFreeBytes,
        }, console.Output, cancellationToken);
    }
}

/// <summary>Builds a source-bound feed for the packed proofs.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("pack-candidate-feed", Description = "Pack a source-bound candidate package feed.")]
internal sealed partial class PackCandidateFeedCommand(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the feed selection.</summary>
    [CommandOption("mode", Validators = [typeof(NonblankOptionValidator)], Description = "Feed to prepare: neutral, reuse or extend-neutral.")]
    public required string Mode { get; set; }

    /// <summary>Gets or sets the checkout to pack.</summary>
    [CommandOption("repository", Validators = [typeof(NonblankOptionValidator)], Description = "Repository checkout to pack.")]
    public required string Repository { get; set; }

    /// <summary>Gets or sets the feed directory.</summary>
    [CommandOption("output", Validators = [typeof(NonblankOptionValidator)], Description = "Fresh feed directory, or the existing neutral feed for extend-neutral.")]
    public required string Output { get; set; }

    /// <summary>Gets or sets the candidate version.</summary>
    [CommandOption("version", Validators = [typeof(NonblankOptionValidator)], Description = "Exact version shared by the candidate packages.")]
    public required string PackageVersion { get; set; }

    /// <summary>Gets or sets the candidate source commit.</summary>
    [CommandOption("source-commit", Validators = [typeof(NonblankOptionValidator)], Description = "Full source commit to record in each package.")]
    public required string SourceCommit { get; set; }

    /// <summary>Gets or sets the SDK host.</summary>
    [CommandOption("dotnet", Validators = [typeof(NonblankOptionValidator)], Description = "Absolute .NET host used to pack.")]
    public required string Dotnet { get; set; }

    /// <summary>Gets or sets an existing CLI package.</summary>
    [CommandOption("package", Validators = [typeof(NonblankOptionValidator)], Description = "Existing candidate CLI package to copy into a fresh feed.")]
    public string? Package { get; set; }

    /// <summary>Gets or sets whether to skip restore.</summary>
    [CommandOption("no-restore", Converter = typeof(NoRestoreConverter), Description = "Use assets from an earlier locked restore.")]
    public bool NoRestore { get; set; }

    /// <inheritdoc />
    protected override async Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        var mode = Mode switch
        {
            "neutral" => PackedCandidateFeed.Mode.Neutral,
            "reuse" => PackedCandidateFeed.Mode.Reuse,
            "extend-neutral" => PackedCandidateFeed.Mode.ExtendNeutral,
            _ => throw new ValidationUsageException("--mode must be neutral, reuse or extend-neutral."),
        };
        if (mode == PackedCandidateFeed.Mode.ExtendNeutral && Package is not null)
            throw new ValidationUsageException("--package cannot be used with --mode extend-neutral, which keeps the feed's CLI archive.");
        var package = ValidationInputs.OptionalPath(Package, "--package");
        var dotnet = DotnetHost.Resolve(Dotnet);
        var output = mode == PackedCandidateFeed.Mode.ExtendNeutral ? Path.GetFullPath(Output) : ValidationInputs.FreshOutput(Output);
        var version = ValidationInputs.CandidateVersion(PackageVersion);
        var sourceCommit = ValidationInputs.CandidateCommit(SourceCommit);
        try
        {
            await PackedCandidateFeed.PrepareAsync(new(
                Path.GetFullPath(Repository), dotnet, output,
                version, sourceCommit, mode, package, NoRestore: NoRestore), cancellationToken);
        }
        catch (PackedCandidateFeed.PreparationException exception)
        {
            console.Error.WriteLine("Candidate feed preparation failed. " + exception.Message);
            if (exception.LogPath is { } logPath)
            {
                try { console.Error.WriteLine(await File.ReadAllTextAsync(logPath, cancellationToken)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    console.Error.WriteLine("Could not read the retained pack log.");
                }
            }
            return 1;
        }
        console.Output.WriteLine("Candidate feed prepared: " + output);
        return 0;
    }
}

/// <summary>Proves packed CLI and prepared-host reuse.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("reuse-package-proof", Description = "Prove reuse with the packed CLI and an independent package-only host.")]
internal sealed partial class ReusePackageProofCommand(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the candidate feed.</summary>
    [CommandOption("feed", Validators = [typeof(NonblankOptionValidator)], Description = "Candidate package feed.")]
    public required string Feed { get; set; }

    /// <summary>Gets or sets the candidate version.</summary>
    [CommandOption("version", Validators = [typeof(NonblankOptionValidator)], Description = "Exact candidate package version.")]
    public required string PackageVersion { get; set; }

    /// <summary>Gets or sets the candidate source commit.</summary>
    [CommandOption("source-commit", Validators = [typeof(NonblankOptionValidator)], Description = "Source commit recorded in the candidate packages.")]
    public required string SourceCommit { get; set; }

    /// <summary>Gets or sets the SDK host.</summary>
    [CommandOption("dotnet", Validators = [typeof(NonblankOptionValidator)], Description = "Absolute .NET host used by the proof.")]
    public required string Dotnet { get; set; }

    /// <summary>Gets or sets the fresh proof directory.</summary>
    [CommandOption("output", Validators = [typeof(NonblankOptionValidator)], Description = "Fresh proof directory outside the checkout and feed.")]
    public required string Output { get; set; }

    /// <inheritdoc />
    protected override Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken) =>
        EvidenceReusePackageProof.RunAsync(Path.GetFullPath(Feed),
            ValidationInputs.CandidateVersion(PackageVersion),
            ValidationInputs.FreshOutput(Output),
            DotnetHost.Resolve(Dotnet),
            ValidationInputs.CandidateCommit(SourceCommit), cancellationToken);
}
