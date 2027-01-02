using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;
using Microsoft.Build.Framework;
using Microsoft.CodeAnalysis;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyCompilerPaths;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyProjectGraph;

namespace ForgeTrust.AppSurface.Evidence.Validation;

internal static partial class PathPolicyCompilation
{
    // Keep selection fixed to the authored sources. Restore can change build order but must
    // never select generated files from earlier builds or recapture a completed context.
    private static async Task CaptureProjectsAsync(CompilerWorkspace workspace, IReadOnlyList<ProjectCaptureKey> selected,
        IEnumerable<ProjectCaptureKey> fallback, PathPolicyProjectGraph graph, CancellationToken cancellationToken)
    {
        var eligible = selected.ToHashSet();
        var owners = selected.Union(fallback).ToArray();
        var firstPass = true;
        while (true)
        {
            if (!firstPass)
                graph = await EvaluateProjectsAsync(workspace, graph.Projects.Keys.ToArray(), includeSources: false, cancellationToken)
                    .ConfigureAwait(false);

            var pending = owners.Where(key => !workspace.IsCaptured(key)).ToArray();
            var plan = PathPolicyCapturePlan.Create(workspace.SnapshotRoot, workspace.Configuration,
                graph, pending, eligible, cancellationToken);
            workspace.ReportProgress?.Invoke($"scheduling {pending.Length} project contexts: " +
                $"{plan.BeforeNested.Count} ordered before nested builds, {plan.ParentBatches.Length + plan.Batches.Length} batches");
            if (firstPass)
            {
                firstPass = false;
                if (plan.RequiresOrderingRestore)
                {
                    await RestoreForOrderingAsync(workspace, pending, plan.SharedRestoreCandidates, cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }

            if (!await CaptureBatchesAsync(plan.ParentBatches).ConfigureAwait(false))
                continue;

            // A restored traversal can omit owners or return no compiler arguments. Complete
            // every predecessor before a child writes generated sources under its parent's glob.
            foreach (var key in plan.BeforeNested)
                await workspace.GetOrLoadAsync(key, cancellationToken).ConfigureAwait(false);

            if (await CaptureBatchesAsync(plan.Batches).ConfigureAwait(false))
                return;

            async Task<bool> CaptureBatchesAsync((PathPolicyBuildSettings Settings, ProjectCaptureKey[] Projects)[] batches)
            {
                foreach (var (settings, group) in batches)
                {
                    var decision = await LoadProjectBatchAsync(workspace, settings, group, graph, cancellationToken)
                        .ConfigureAwait(false);
                    if (!decision.RequiresReplan)
                        continue;

                    // Each interrupted traversal must remove at least one eligible caller.
                    var individual = decision.OwnersToIsolate.ToHashSet(PathComparer);
                    if (eligible.RemoveWhere(key => individual.Contains(key.ProjectPath)) == 0)
                        throw new InvalidOperationException("The restored batch did not identify any eligible owners to reschedule.");
                    return false;
                }
                return true;
            }
        }
    }

    /// <summary>Exposes restore-dependent references across all pending builds before any of them can write compiler outputs.</summary>
    /// <remarks>A nested project's generated sources can force separate compiler captures without
    /// requiring separate restores. Group ordinary SDK entry points by their outer restore properties.
    /// Keep response files, fixture feeds and custom restore hooks on the original entry project.</remarks>
    private static async Task RestoreForOrderingAsync(CompilerWorkspace workspace, ProjectCaptureKey[] pending,
        IReadOnlySet<string> sharedCandidates, CancellationToken cancellationToken)
    {
        var owners = pending.DistinctBy(key => key.ProjectPath, PathComparer).ToArray();
        var shared = owners.Where(key => sharedCandidates.Contains(key.ProjectPath))
            .GroupBy(key => PathPolicyBuildSettings.ForCapture(key.ProjectPath,
                RelativePath(workspace.SnapshotRoot, key.ProjectPath), workspace.Configuration));
        var restored = new HashSet<string>(PathComparer);
        foreach (var compatible in shared.Where(group => group.Count() >= PathPolicyBatchDecision.MinimumOwners))
        {
            var driver = PathUtils.PathUnder(workspace.ScratchRoot, Guid.NewGuid().ToString("N") + ".proj");
            await File.WriteAllTextAsync(driver, CreateRestoreTraversal(compatible).ToString(), cancellationToken);
            await RestoreAsync(compatible.Key.RestoreArguments(driver), workspace.Configuration,
                string.Join(", ", compatible.Select(key => workspace.OwnerFor(key).EntryPath))).ConfigureAwait(false);
            restored.UnionWith(compatible.Select(key => key.ProjectPath));
        }

        // One restore covers all frameworks of an individual entry and preserves its response files and feed.
        foreach (var project in owners.Select(key => key.ProjectPath).Where(path => !restored.Contains(path)))
        {
            var entry = RelativePath(workspace.SnapshotRoot, project);
            var settings = PathPolicyBuildSettings.ForCapture(project, entry, workspace.Configuration,
                docsOverlayPath: workspace.ProjectSettings.DocsOverlayPath);
            var arguments = settings.RestoreArguments(project);
            await workspace.AddFixtureArgumentsAsync(entry, arguments, cancellationToken).ConfigureAwait(false);
            await RestoreAsync(arguments, entry).ConfigureAwait(false);
        }

        async Task RestoreAsync(List<string> arguments, string subject, string? projects = null)
        {
            var stage = new SdkStage(PathPolicyStageKind.Restore, StageName("restore", Guid.NewGuid().ToString("N")), CompilationTimeout,
                "SDK restore for compiler ordering", subject, ProgressSubject: projects);
            var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, arguments, workspace.SnapshotRoot);
            await RunSdkAsync(workspace, stage, start, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs one traversal and records only the compiler responses admitted by the restored graph.</summary>
    /// <returns>The filter's decision, including any callers to isolate before scheduling further builds.</returns>
    private static async Task<PathPolicyBatchDecision> LoadProjectBatchAsync(CompilerWorkspace workspace,
        PathPolicyBuildSettings settings, ProjectCaptureKey[] group, PathPolicyProjectGraph graph, CancellationToken cancellationToken)
    {
        var dependencies = graph.FindDependencies(group.Select(item => item.ProjectPath), cancellationToken)
            .Where(graph.Projects.ContainsKey).ToArray();
        var includesNested = group.Any(key => graph.NestedProjects.Contains(key.ProjectPath))
            || dependencies.Any(graph.NestedProjects.Contains);
        var request = new PathPolicyBatchRequest(settings, dependencies, includesNested);
        var (directory, driver, targets) = await WriteBatchBuildFilesAsync(workspace.ScratchRoot, group, request, cancellationToken)
            .ConfigureAwait(false);
        var nodes = Math.Clamp(Environment.ProcessorCount, 1, 4);
        var arguments = settings.CaptureArguments(driver);
        arguments.AddRange(["-nologo", "-v:q", $"-m:{nodes}",
            $"-p:{PathPolicyMsBuild.CaptureImportProperty}={PathPolicyMsBuild.EscapePath(targets)}"]);
        var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, arguments, workspace.SnapshotRoot);
        start.Environment[PathPolicyMsBuild.ValidatorProperty] = typeof(PathPolicyCompilation).Assembly.Location;

        // MSBuild appends the absolute project path to compiler errors.
        var stage = new SdkStage(PathPolicyStageKind.Batch, StageName("batch", directory), CompilationTimeout,
            "SDK compiler-context acquisition", workspace.Configuration,
            ResolveOwner: detail => group.Where(key => detail.Contains(key.ProjectPath, StringComparison.Ordinal))
                .Select(key => workspace.OwnerFor(key).ToString()).FirstOrDefault(),
            ProgressSubject: string.Join(", ", group.Select(key => workspace.OwnerFor(key))));
        await RunSdkAsync(workspace, stage, start, cancellationToken).ConfigureAwait(false);
        var decision = JsonSerializer.Deserialize<PathPolicyBatchDecision>(
            await File.ReadAllTextAsync(PathPolicyBatchRequest.DecisionFile(directory), cancellationToken))!;
        if (decision.BatchOwners.Length > 0)
        {
            workspace.ReportProgress?.Invoke($"batch admitted {decision.BatchOwners.Length} of {group.Length} owners");
            var admitted = decision.BatchOwners.ToHashSet(PathComparer);
            await ReadBatchCapturesAsync(workspace, directory, group.Where(key => admitted.Contains(key.ProjectPath)),
                cancellationToken).ConfigureAwait(false);
        }
        return decision;
    }

    // Both the restore-only pass and the compiler driver must give NuGet the same escaped entry paths.
    private static XElement CreateRestoreTraversal(IEnumerable<ProjectCaptureKey> group) =>
        new("Project",
            new XElement("Import", new XAttribute("Project", "$(MSBuildToolsPath)/NuGet.targets")),
            new XElement("ItemGroup", group.Select(key => new XElement("RestoreGraphProjectInputItems",
                new XAttribute("Include", PathPolicyMsBuild.EscapePath(key.ProjectPath))))));

    /// <summary>Writes a traversal driver for independent owners and a capture import that preserves native reference negotiation.</summary>
    /// <returns>The fresh response directory and the absolute paths of both generated files.</returns>
    private static async Task<(string Directory, string Driver, string Targets)> WriteBatchBuildFilesAsync(
        string scratchRoot, IEnumerable<ProjectCaptureKey> group, PathPolicyBatchRequest request, CancellationToken cancellationToken)
    {
        // The caller can reuse scratch for a warm build. Never consume a prior capture.
        var directory = Directory.CreateDirectory(PathUtils.PathUnder(scratchRoot, Guid.NewGuid().ToString("N"))).FullName;
        var driver = PathUtils.PathUnder(directory, "build.proj");
        var targets = PathPolicyBatchRequest.CaptureTargets(directory);
        var escapedDirectory = PathPolicyMsBuild.EscapePath(directory);
        await File.WriteAllTextAsync(PathPolicyBatchRequest.InputFile(directory), JsonSerializer.Serialize(request), cancellationToken);
        var traversal = CreateRestoreTraversal(group);
        traversal.Add(
            new XElement("UsingTask", new XAttribute("TaskName", typeof(PathPolicyBatchFilterTask).FullName!),
                new XAttribute("AssemblyFile", PathPolicyMsBuild.ValidatorReference)),
            new XElement("Target", new XAttribute("Name", "Build"),
                new XElement(nameof(PathPolicyBatchFilterTask),
                    new XAttribute(nameof(PathPolicyBatchFilterTask.Projects), "@(RestoreGraphProjectInputItems)"),
                    new XAttribute(nameof(PathPolicyBatchFilterTask.Directory), escapedDirectory),
                    new XElement("Output", new XAttribute("TaskParameter", nameof(PathPolicyBatchFilterTask.CompatibleProjects)),
                        new XAttribute("ItemName", "_PathPolicyProjects"))),
                new XElement("MSBuild", new XAttribute("Projects", "@(_PathPolicyProjects)"),
                    new XAttribute("Targets", PathPolicyMsBuild.CaptureTarget), new XAttribute("BuildInParallel", "true"))));
        await File.WriteAllTextAsync(driver, traversal.ToString(), cancellationToken);
        var capture = new XElement("Project");
        AddCaptureTarget(capture, directory, false, new XAttribute("DependsOnTargets", "Build"));
        await File.WriteAllTextAsync(targets, capture.ToString(), cancellationToken);
        return (directory, driver, targets);
    }

    /// <summary>Adds the same compiler response task to both solution and batch imports.</summary>
    /// <remarks>A traversal invokes the target directly, while a solution hooks CoreCompile. Only the shared checkout
    /// needs the declared build outputs to distinguish generated sources from untracked compiler inputs.</remarks>
    private static void AddCaptureTarget(XElement project, string directory, bool sharedCheckout, params XAttribute[] trigger) =>
        project.Add(
            new XElement("UsingTask", new XAttribute("TaskName", typeof(PathPolicyCaptureTask).FullName!),
                new XAttribute("AssemblyFile", PathPolicyMsBuild.ValidatorReference)),
            new XElement("Target", new XAttribute("Name", PathPolicyMsBuild.CaptureTarget), trigger,
                new XElement(nameof(PathPolicyCaptureTask),
                    new XAttribute(nameof(PathPolicyCaptureTask.ProjectPath), "$(MSBuildProjectFullPath)"),
                    new XAttribute(nameof(PathPolicyCaptureTask.Directory), PathPolicyMsBuild.EscapePath(directory)),
                    // The SDK deliberately omits global usings and framework attributes from FileWrites.
                    sharedCheckout ? new XAttribute(nameof(PathPolicyCaptureTask.BuildOutputs),
                        "@(FileWrites);$(GeneratedGlobalUsingsFile);$(TargetFrameworkMonikerAssemblyAttributesPath)") : null,
                    CaptureFields.TaskBindings())));

    /// <summary>Loads responses for owners that remained compatible after restore. Empty arguments request individual recapture.</summary>
    private static async Task ReadBatchCapturesAsync(CompilerWorkspace workspace, string directory,
        IEnumerable<ProjectCaptureKey> group, CancellationToken cancellationToken)
    {
        // Share metadata only while reading this completed build. A later build may
        // overwrite a reference at the same path, and aliases must stay owner-specific.
        var references = new Dictionary<(string, MetadataReferenceProperties), MetadataReference>();
        foreach (var key in group)
        {
            var owner = workspace.OwnerFor(key);
            var file = key.CaptureFile(directory);
            if (!File.Exists(file))
                throw new InvalidOperationException($"SDK returned no compiler response for '{owner}'.");
            var capture = JsonSerializer.Deserialize<CompilerCapture>(await File.ReadAllTextAsync(file, cancellationToken))!;
            // An incremental build may not have run CoreCompile. Leave these projects to
            // the ordinary per-owner capture, which can force a fresh compiler invocation.
            if (capture.CompilerArguments.Count > 0)
                workspace.RecordCapture(key,
                    await workspace.Models.BuildAsync(owner, capture, key.ProjectPath, cancellationToken, references));
        }
    }
}

/// <summary>Records the completed SDK build's compiler command line for one selected project.</summary>
/// <remarks>The solution and supplemental traversals use the same compiler response format.</remarks>
public sealed class PathPolicyCaptureTask : ITask
{
    /// <inheritdoc />
    public IBuildEngine BuildEngine { get; set; } = null!;

    /// <inheritdoc />
    public ITaskHost HostObject { get; set; } = null!;

    /// <summary>Gets or sets the absolute path of the project that produced these arguments.</summary>
    [Required]
    public string ProjectPath { get; set; } = null!;

    /// <summary>Gets or sets the run-owned response directory.</summary>
    [Required]
    public string Directory { get; set; } = null!;

    /// <summary>Gets or sets the target framework of the completed build.</summary>
    [Required]
    public string Framework { get; set; } = null!;

    /// <summary>Gets or sets the SDK test-project marker. An absent marker means production.</summary>
    public string IsTest { get; set; } = "";

    /// <summary>Gets or sets the compiler arguments in SDK order. An empty list requests individual recapture.</summary>
    public ITaskItem[] Arguments { get; set; } = [];

    /// <summary>Gets or sets the compiler's generated-source location for validation by the caller.</summary>
    public string Generated { get; set; } = "";

    /// <summary>Gets or sets the restored package root, when provided by the SDK.</summary>
    public string Packages { get; set; } = "";

    /// <summary>Gets or sets outputs declared by the shared build. Only these generated inputs may supplement tracked
    /// checkout sources. Isolated snapshot builds omit this list.</summary>
    public ITaskItem[] BuildOutputs { get; set; } = [];

    /// <summary>Writes a single compiler response to the batch directory.</summary>
    /// <returns>True after the response has been written. Write errors fail the build.</returns>
    public bool Execute()
    {
        var file = new ProjectCaptureKey(ProjectPath, Framework).CaptureFile(Directory);
        var capture = new CompilerCapture(Framework, CompilerCapture.ParseTestFlag(IsTest),
            Arguments.Select(item => item.ItemSpec).ToArray(), Generated, Packages)
        {
            GeneratedInputs = BuildOutputs.Where(item => item.ItemSpec.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                .Select(item => item.GetMetadata("FullPath")).ToArray(),
        };
        File.WriteAllText(file, JsonSerializer.Serialize(capture));
        return true;
    }
}
