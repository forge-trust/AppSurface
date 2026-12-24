using System.Diagnostics;
using CliFx;
using CliFx.Binding;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;

namespace ForgeTrust.AppSurface.Cli;

/// <summary>Replaces the protected test restore and build. Produces no assertion or test result.</summary>
[Command(CommandName, Description = "Prepare one protected Release test build on the pinned Linux ARM64 worker.")]
internal sealed partial class EvidencePrepareTestsCommand(EvidenceCliWorkflow workflow) : EvidenceNamedPlanningCommandBase(workflow)
{
    internal const string CommandName = "evidence prepare-tests";

    /// <summary>Gets or sets the fresh external record directory.</summary>
    [CommandOption("output", Description = "Required fresh external directory for test-build.json.")]
    public string OutputDirectory { get; set; } = string.Empty;

    /// <summary>Gets or sets whether the protected restore must honor existing package locks.</summary>
    [CommandOption("locked-mode", Description = "Use locked mode for the single protected restore.")]
    public bool LockedMode { get; set; }

    /// <inheritdoc />
    public override async ValueTask ExecuteAsync(IConsole console)
    {
        try
        {
            var clock = Stopwatch.StartNew();
            var token = console.RegisterCancellationHandler();
            var plan = (await Workflow.ResolveAsync(CreatePlanningRequest(), token)).Plan;
            TestBuildRecordReader.Project(plan);
            if (string.IsNullOrWhiteSpace(OutputDirectory))
                throw TestBuildRecordReader.Failure("preparation output");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(plan.Profile.Producers[0].TimeoutSeconds));
            using var job = ProtectedJobFactory(ProtectedTestOperation.Prepare) ?? throw TestBuildRecordReader.Failure("worker state");
            var (pin, record) = await ProtectedTestBuild.PrepareAsync(job, plan, OutputDirectory, LockedMode, deadline.Token);
            await console.Output.WriteLineAsync($"Prepared Release test-build.json SHA256={pin}");
            await console.Output.WriteLineAsync($"Restore {record.RestoreMilliseconds} ms, build {record.BuildMilliseconds} ms, "
                + $"inventory {record.InventoryMilliseconds} ms, preparation total {clock.ElapsedMilliseconds} ms.");
        }
        catch (Exception e) when (e is EvidencePlanningException or EvidenceCliException)
        {
            throw new CommandException(e.Message);
        }
        catch (Exception e) when (TestBuildRecordReader.IsInputError(e) || e is OperationCanceledException)
        {
            throw new CommandException(TestBuildRecordReader.Failure("preparation").Message);
        }
    }
}

/// <summary>Shared options for consumers that resolve a policy before reading a prepared test build.</summary>
internal abstract class EvidenceBoundPlanningCommandBase(EvidenceCliWorkflow workflow) : EvidenceNamedPlanningCommandBase(workflow)
{
    /// <summary>Gets or sets the path to the protected build record.</summary>
    [CommandOption("test-build", Description = TestBuildCommandInputs.RecordHelp)]
    public string? TestBuild { get; set; }

    /// <summary>Gets or sets the independent expected hash of the protected record.</summary>
    [CommandOption("expected-test-build-sha256", Description = TestBuildCommandInputs.PinHelp)]
    public string? ExpectedTestBuildSha256 { get; set; }

    /// <summary>Requires the option pair exactly when a prebuilt project is selected.</summary>
    protected async Task<ProtectedTestBuild?> BindAsync(ProtectedTestJob? job, EvidencePlan plan, string output,
        bool incompatibleOptions, CancellationToken token)
    {
        if (job is null)
        {
            if (TestBuildRecordReader.Selected(plan))
                throw TestBuildRecordReader.Failure("prebuilt selection requires --test-build and --expected-test-build-sha256");
            return null;
        }
        if (!TestBuildRecordReader.Selected(plan) || incompatibleOptions)
            throw TestBuildRecordReader.Failure("selection or command options");
        TestBuildRecordReader.Project(plan);
        job.CheckExternal(output);
        TestBuildInventory.RequireDisjoint(output, Path.GetDirectoryName(Path.GetFullPath(TestBuild!))!);
        var build = await ProtectedTestBuild.OpenAsync(job, plan, TestBuild!, ExpectedTestBuildSha256!, token);
        TestBuildInventory.Claim(output);
        return build;
    }
}

/// <summary>Checks for active protected state before accepting a test build or starting a new run.</summary>
internal static class TestBuildCommandInputs
{
    internal const string RecordHelp = "Protected test-build.json from evidence prepare-tests. Requires --expected-test-build-sha256.";
    internal const string PinHelp = "Independent lowercase SHA-256 from the protected build step. Requires --test-build.";

    /// <summary>Ordinary jobs without a controller directory need no protected environment or file access.</summary>
    internal static ProtectedTestJob? CreateJob(ProtectedTestOperation operation) =>
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APPSURFACE_TEST_STATE"))
            ? null
            : new(PathUtils.FindRepositoryRoot(Directory.GetCurrentDirectory()), operation,
                Environment.GetEnvironmentVariable, new BoundedChildProcessRunner());

    /// <summary>Revokes a prior result before option or policy validation, even if both binding options are missing.</summary>
    internal static ProtectedTestJob? Open(Func<ProtectedTestOperation, ProtectedTestJob?> factory,
        string? path, string? pin, bool run = false)
    {
        var unbound = path is null && pin is null;
        if (unbound && !run)
            return null;
        ProtectedTestJob? job;
        try
        {
            job = factory(run ? ProtectedTestOperation.Run : ProtectedTestOperation.Read);
        }
        catch (Exception e) when (TestBuildRecordReader.IsInputError(e))
        {
            throw TestBuildRecordReader.Failure("worker state");
        }

        if (unbound)
        {
            job?.Dispose();
            return null;
        }
        if (job is null)
            throw TestBuildRecordReader.Failure("worker state");
        if (string.IsNullOrWhiteSpace(path) || !TestBuildIdentity.IsDigest(pin))
        {
            job.Dispose();
            throw TestBuildRecordReader.Failure("required --test-build and --expected-test-build-sha256 pair");
        }
        return job;
    }
}
