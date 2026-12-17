using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;
using Microsoft.Build.Framework;
using Microsoft.CodeAnalysis;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyProjectGraph;

namespace ForgeTrust.AppSurface.Evidence.Validation;

internal static partial class PathPolicyCompilation
{
    /// <summary>Partitions the selected owners before any compiler build can change the snapshot.</summary>
    /// <param name="IndividualFirst">Ordered captures that must finish before nested projects write generated sources.</param>
    /// <param name="BatchCandidates">Remaining owners, still subject to batch compatibility checks and individual fallback.</param>
    private sealed record ProjectCapturePlan(
        IReadOnlyList<ProjectCaptureKey> IndividualFirst, IReadOnlyList<ProjectCaptureKey> BatchCandidates);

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
                graph = await EvaluateProjectsAsync(workspace, graph.Projects.Keys.ToArray(), cancellationToken)
                    .ConfigureAwait(false);

            var pending = owners.Where(key => !workspace.IsCaptured(key)).ToArray();
            var plan = PlanProjectCaptures(pending, graph, cancellationToken);
            var candidates = plan.BatchCandidates.Where(eligible.Contains).ToArray();
            var batches = SelectCompatibleBatches(workspace, candidates, graph, cancellationToken).ToArray();

            // One traversal already restores all its owners before building. With separate builds
            // a later restore can reveal a parent after an earlier child has written into obj.
            if (firstPass)
            {
                firstPass = false;
                var singleBatch = batches.Length == 1 && batches[0].Projects.Length == pending.Length;
                if (pending.Length > 1 && !singleBatch && FindProjectOverlaps(graph.Projects.Keys).Nested.Count > 0)
                {
                    await RestoreForOrderingAsync(workspace, pending, batches, cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }

            foreach (var key in plan.IndividualFirst)
                await workspace.GetOrLoadAsync(key, cancellationToken).ConfigureAwait(false);

            var replan = false;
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
                replan = true;
                break;
            }
            if (!replan)
                return;
        }
    }

    /// <summary>Orders captures whose default source globs could pick up a nested project's generated attributes.</summary>
    /// <returns>Both parts of the schedule. Unselected projects build through their actual consumers.</returns>
    private static ProjectCapturePlan PlanProjectCaptures(IReadOnlyList<ProjectCaptureKey> selections,
        PathPolicyProjectGraph graph, CancellationToken cancellationToken)
    {
        var individualFirst = new List<ProjectCaptureKey>();
        while (selections.Count > 0)
        {
            var owners = selections.Select(item => item.ProjectPath).ToArray();
            var projects = graph.FindDependencies(owners, cancellationToken);
            projects.UnionWith(owners);
            var (enclosing, nested) = FindProjectOverlaps(projects);
            if (enclosing.Count == 0)
                break;

            // A selected caller can build either side of an overlap through a reference.
            // Finish callers that only build enclosing projects first, then reconsider the rest.
            graph.ExpandConsumers(enclosing, cancellationToken);
            graph.ExpandConsumers(nested, cancellationToken);
            var first = selections.Where(item => enclosing.Contains(item.ProjectPath) && !nested.Contains(item.ProjectPath)).ToArray();
            if (first.Length == 0)
            {
                // One SDK build can require both projects. Keep its reference order intact.
                first = selections.Where(item => enclosing.Contains(item.ProjectPath))
                    .OrderBy(item => Path.GetDirectoryName(item.ProjectPath), PathComparer).ToArray();
            }
            individualFirst.AddRange(first);
            selections = selections.Except(first).ToArray();
        }

        return new(individualFirst, selections);
    }

    private static (HashSet<string> Enclosing, HashSet<string> Nested) FindProjectOverlaps(IEnumerable<string> projects)
    {
        var byDirectory = projects.ToLookup(project => Path.GetDirectoryName(project)!, PathComparer);
        var enclosing = new HashSet<string>(PathComparer);
        var nested = new HashSet<string>(PathComparer);
        foreach (var directory in byDirectory)
        {
            var parent = Path.GetDirectoryName(directory.Key);
            while (parent is not null)
            {
                if (byDirectory.Contains(parent))
                {
                    enclosing.UnionWith(byDirectory[parent]);
                    nested.UnionWith(directory);
                }
                parent = Path.GetDirectoryName(parent);
            }
        }
        return (enclosing, nested);
    }

    /// <summary>Exposes restore-dependent references across all pending builds before any of them can write compiler outputs.</summary>
    private static async Task RestoreForOrderingAsync(CompilerWorkspace workspace, ProjectCaptureKey[] pending,
        (PathPolicyBuildSettings Settings, ProjectCaptureKey[] Projects)[] batches, CancellationToken cancellationToken)
    {
        foreach (var (settings, group) in batches)
        {
            var driver = PathUtils.PathUnder(workspace.ScratchRoot, Guid.NewGuid().ToString("N") + ".proj");
            await File.WriteAllTextAsync(driver, CreateRestoreTraversal(group).ToString(), cancellationToken);
            await RestoreAsync(settings.RestoreArguments(driver), workspace.Configuration).ConfigureAwait(false);
        }

        // Preserve response files, package feeds and framework selection for individual owners.
        foreach (var key in pending.Except(batches.SelectMany(batch => batch.Projects)))
        {
            var owner = workspace.OwnerFor(key);
            var settings = PathPolicyBuildSettings.ForCapture(key.ProjectPath, owner.EntryPath, workspace.Configuration, key.TargetFramework);
            var arguments = settings.RestoreArguments(key.ProjectPath);
            await workspace.AddFixtureArgumentsAsync(owner.EntryPath, arguments, cancellationToken).ConfigureAwait(false);
            await RestoreAsync(arguments, owner.ToString()).ConfigureAwait(false);
        }

        async Task RestoreAsync(List<string> arguments, string subject)
        {
            var stage = new SdkStage(StageName("restore", Guid.NewGuid().ToString("N")), CompilationTimeout,
                "SDK restore for compiler ordering", subject);
            var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, arguments, workspace.SnapshotRoot);
            await RunSdkAsync(stage, start, workspace.LogDirectory, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs one traversal and records only the compiler responses admitted by the restored graph.</summary>
    /// <returns>The filter's decision, including any callers to isolate before scheduling further builds.</returns>
    private static async Task<PathPolicyBatchDecision> LoadProjectBatchAsync(CompilerWorkspace workspace,
        PathPolicyBuildSettings settings, ProjectCaptureKey[] group, PathPolicyProjectGraph graph, CancellationToken cancellationToken)
    {
        var dependencies = graph.FindDependencies(group.Select(item => item.ProjectPath), cancellationToken)
            .Where(graph.Projects.ContainsKey).ToArray();
        var request = new PathPolicyBatchRequest(settings, dependencies);
        var (directory, driver, targets) = await WriteBatchBuildFilesAsync(workspace.ScratchRoot, group, request, cancellationToken)
            .ConfigureAwait(false);
        // Debug and Release can be building concurrently on the same runner.
        var nodes = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        var arguments = settings.CaptureArguments(driver);
        arguments.AddRange(["-nologo", "-v:q", $"-m:{nodes}", $"-p:{PathPolicyMsBuild.CaptureImportProperty}={targets}"]);
        var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, arguments, workspace.SnapshotRoot);
        start.Environment[PathPolicyMsBuild.ValidatorProperty] = typeof(PathPolicyCompilation).Assembly.Location;

        // MSBuild appends the absolute project path to compiler errors.
        var stage = new SdkStage(StageName("batch", directory), CompilationTimeout,
            "SDK compiler-context acquisition", workspace.Configuration,
            ResolveOwner: detail => group.Where(key => detail.Contains(key.ProjectPath, StringComparison.Ordinal))
                .Select(key => workspace.OwnerFor(key).ToString()).FirstOrDefault());
        await RunSdkAsync(stage, start, workspace.LogDirectory, cancellationToken).ConfigureAwait(false);
        var decision = JsonSerializer.Deserialize<PathPolicyBatchDecision>(
            await File.ReadAllTextAsync(PathPolicyBatchRequest.DecisionFile(directory), cancellationToken))!;
        if (decision.BatchOwners.Length > 0)
        {
            var admitted = decision.BatchOwners.ToHashSet(PathComparer);
            await ReadBatchCapturesAsync(workspace, directory, group.Where(key => admitted.Contains(key.ProjectPath)),
                cancellationToken).ConfigureAwait(false);
        }
        return decision;
    }

    /// <summary>Groups compatible owners, leaving singletons and custom dependency graphs to individual capture.</summary>
    private static IEnumerable<(PathPolicyBuildSettings Settings, ProjectCaptureKey[] Projects)> SelectCompatibleBatches(
        CompilerWorkspace workspace, IReadOnlyList<ProjectCaptureKey> selections,
        PathPolicyProjectGraph graph, CancellationToken cancellationToken)
    {
        // The capture import is a global property. Keep it out of the entire build graph
        // of any owner that relies on its own import or has a nonstandard build context.
        var individual = graph.Projects.Values.Where(item => !item.CanBatch
                || PathPolicyFixtureFeed.GetPackageFamily(RelativePath(workspace.SnapshotRoot, item.ProjectPath)) is not null)
            .Select(item => item.ProjectPath).ToHashSet(PathComparer);
        graph.ExpandConsumers(individual, cancellationToken);
        var groups = selections.Where(item => !individual.Contains(item.ProjectPath))
            .GroupBy(item => PathPolicyBuildSettings.ForCapture(item.ProjectPath, workspace.OwnerFor(item).EntryPath,
                workspace.Configuration, item.TargetFramework));
        foreach (var group in groups)
        {
            // A reference can drop TargetFramework before early imports. Running the same project as
            // an explicit owner in that build could overwrite the assembly consumed by its callers.
            var remaining = group.ToArray();
            while (remaining.Length >= PathPolicyBatchDecision.MinimumOwners)
            {
                var dependencies = graph.FindDependencies(remaining.Select(item => item.ProjectPath), cancellationToken);
                var roots = remaining.Where(item => !dependencies.Contains(item.ProjectPath)).ToArray();
                if (roots.Length == 0)
                    break; // Leave cycles to the SDK's individual build diagnostics.
                if (roots.Length >= PathPolicyBatchDecision.MinimumOwners)
                    yield return (group.Key, roots);
                remaining = remaining.Where(item => dependencies.Contains(item.ProjectPath)).ToArray();
            }
        }
    }

    // Both the restore-only pass and the compiler driver must give NuGet the same escaped entry paths.
    private static XElement CreateRestoreTraversal(IEnumerable<ProjectCaptureKey> group) =>
        new("Project",
            new XElement("Import", new XAttribute("Project", "$(MSBuildToolsPath)/NuGet.targets")),
            new XElement("ItemGroup", group.Select(key => new XElement("RestoreGraphProjectInputItems",
                new XAttribute("Include", EscapeItem(key.ProjectPath))))));

    /// <summary>Writes a traversal driver for independent owners and a capture import that preserves native reference negotiation.</summary>
    /// <returns>The fresh response directory and the absolute paths of both generated files.</returns>
    private static async Task<(string Directory, string Driver, string Targets)> WriteBatchBuildFilesAsync(
        string scratchRoot, IEnumerable<ProjectCaptureKey> group, PathPolicyBatchRequest request, CancellationToken cancellationToken)
    {
        // The caller can reuse scratch for a warm build. Never consume a prior capture.
        var directory = Directory.CreateDirectory(PathUtils.PathUnder(scratchRoot, Guid.NewGuid().ToString("N"))).FullName;
        var driver = PathUtils.PathUnder(directory, "build.proj");
        var targets = PathPolicyBatchRequest.CaptureTargets(directory);
        await File.WriteAllTextAsync(PathPolicyBatchRequest.InputFile(directory), JsonSerializer.Serialize(request), cancellationToken);
        var traversal = CreateRestoreTraversal(group);
        traversal.Add(
            new XElement("UsingTask", new XAttribute("TaskName", typeof(PathPolicyBatchFilterTask).FullName!),
                new XAttribute("AssemblyFile", PathPolicyMsBuild.ValidatorReference)),
            new XElement("Target", new XAttribute("Name", "Build"),
                new XElement(nameof(PathPolicyBatchFilterTask),
                    new XAttribute(nameof(PathPolicyBatchFilterTask.Projects), "@(RestoreGraphProjectInputItems)"),
                    new XAttribute(nameof(PathPolicyBatchFilterTask.Directory), "$(MSBuildThisFileDirectory)"),
                    new XElement("Output", new XAttribute("TaskParameter", nameof(PathPolicyBatchFilterTask.CompatibleProjects)),
                        new XAttribute("ItemName", "_PathPolicyProjects"))),
                new XElement("MSBuild", new XAttribute("Projects", "@(_PathPolicyProjects)"),
                    new XAttribute("Targets", PathPolicyMsBuild.CaptureTarget), new XAttribute("BuildInParallel", "true"))));
        await File.WriteAllTextAsync(driver, traversal.ToString(), cancellationToken);
        await File.WriteAllTextAsync(targets, $"""
            <Project>
              <UsingTask TaskName="{typeof(PathPolicyCaptureTask).FullName}"
                         AssemblyFile="{PathPolicyMsBuild.ValidatorReference}" />
              <Target Name="{PathPolicyMsBuild.CaptureTarget}" DependsOnTargets="Build">
                <{nameof(PathPolicyCaptureTask)}
                    {nameof(PathPolicyCaptureTask.ProjectPath)}="$(MSBuildProjectFullPath)"
                    {nameof(PathPolicyCaptureTask.Directory)}="$(MSBuildThisFileDirectory)"
                    {nameof(PathPolicyCaptureTask.Framework)}="$(TargetFramework)"
                    {nameof(PathPolicyCaptureTask.IsTest)}="$(IsTestProject)"
                    {nameof(PathPolicyCaptureTask.Arguments)}="@(CscCommandLineArgs)"
                    {nameof(PathPolicyCaptureTask.Generated)}="$(CompilerGeneratedFilesOutputPath)"
                    {nameof(PathPolicyCaptureTask.Packages)}="$(NuGetPackageRoot)" />
              </Target>
            </Project>
            """, cancellationToken);
        return (directory, driver, targets);
    }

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
            var file = CaptureFile(directory, key.ProjectPath, key.TargetFramework);
            if (!File.Exists(file))
                throw new InvalidOperationException($"SDK returned no compiler response for '{owner}'.");
            var capture = JsonSerializer.Deserialize<CompilerCapture>(await File.ReadAllTextAsync(file, cancellationToken))!;
            // An incremental build may not have run CoreCompile. Leave these projects to
            // the ordinary per-owner capture, which can force a fresh compiler invocation.
            if (capture.CompilerArguments.Count > 0)
                workspace.RecordBatchCapture(key,
                    await CreateLoadedContextAsync(workspace, owner, capture, key.ProjectPath, cancellationToken, references));
        }
    }

    /// <summary>Names a compiler response by absolute project and framework within a configuration's batch.</summary>
    internal static string CaptureFile(string directory, string project, string framework) =>
        PathUtils.PathUnder(directory, Hash(project + "|" + framework) + ".json");

    // XML encoding alone does not stop MSBuild expanding wildcards, properties or item separators.
    private static string EscapeItem(string path) =>
        string.Concat(path.Select(c => "%$@();' *?".Contains(c) ? $"%{(int)c:X2}" : c.ToString()));
}

/// <summary>Records the completed SDK build's compiler command line for one selected project.</summary>
/// <remarks>Only the path-policy traversal target invokes this task. Project references run their normal Build target.</remarks>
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

    /// <summary>Writes a single compiler response to the batch directory.</summary>
    /// <returns>True after the response has been written. Write errors fail the build.</returns>
    public bool Execute()
    {
        var file = PathPolicyCompilation.CaptureFile(Directory, ProjectPath, Framework);
        var capture = new PathPolicyCompilation.CompilerCapture(Framework, bool.TryParse(IsTest, out var test) && test,
            Arguments.Select(item => item.ItemSpec).ToArray(), Generated, Packages);
        File.WriteAllText(file, JsonSerializer.Serialize(capture));
        return true;
    }
}
