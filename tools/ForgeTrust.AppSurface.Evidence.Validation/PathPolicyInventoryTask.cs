using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Inputs for one SDK inventory pass over a single immutable snapshot and configuration.</summary>
/// <param name="Root">Absolute snapshot root used to identify standalone consumer projects.</param>
/// <param name="Configuration">Build configuration shared by all evaluations.</param>
/// <param name="Projects">Ordered absolute paths of the projects to evaluate, including projects outside the solution.</param>
/// <param name="DocsOverlayPath">Absolute head overlay for Docs fixtures, or null when using the source-built feed.</param>
/// <param name="HasResponses">Whether the inventory driver forwards an owner's automatic response files.
/// These globals apply only to discovery. Each compiler invocation still needs its own entry point.</param>
/// <param name="IncludeSources">Collect compile and staged items for initial ownership. A later scheduling pass
/// needs fresh references and output paths but must retain the original source selection.</param>
internal sealed record PathPolicyInventoryRequest(string Root, string Configuration, IReadOnlyCollection<string> Projects,
    string? DocsOverlayPath, bool HasResponses, bool IncludeSources);

/// <summary>One fixture source compiled separately from the normal project inputs.</summary>
/// <param name="Path">Absolute source path declared in this framework's SDK inventory.</param>
/// <param name="AssemblyName">Optional assembly identity for the staged program. Defaults to the compiler owner's identity.</param>
internal sealed record StagedFixtureSource(string Path, string? AssemblyName)
{
    /// <summary>MSBuild item queried by both the shared inventory and the command-line response-file inventory.</summary>
    internal const string ItemName = "PathPolicyStagedSource";
}

/// <summary>Evaluated items for a single target framework before any build targets run.</summary>
/// <param name="TargetFramework">Framework used for compiler capture.</param>
/// <param name="CompilePaths">Absolute paths of the evaluated Compile items, including links.</param>
/// <param name="ProjectReferences">Dependencies visible when built directly or as a single-target project reference.</param>
internal sealed record ProjectEvaluationContext(string TargetFramework, string[] CompilePaths, string[] ProjectReferences)
{
    /// <summary>Staged programs grouped by directory at binding time. Empty for ordinary projects and graph-only queries.</summary>
    public StagedFixtureSource[] StagedSources { get; init; } = [];

    /// <summary>Preserves dependencies that MSBuild sees only when it drops the explicit framework on a reference.</summary>
    /// <param name="initialReferences">References from discovery before setting TargetFramework.</param>
    /// <param name="singleTarget">Whether the project declares only TargetFramework, as determined by <see cref="ProjectInventory.SelectFrameworks"/>.</param>
    /// <returns>The explicit framework's sources and references, including initial dependencies only for single-target builds.</returns>
    internal ProjectEvaluationContext ReconcileReferences(IEnumerable<string> initialReferences, bool singleTarget) =>
        singleTarget
            ? this with { ProjectReferences = ProjectReferences.Union(initialReferences, PathPolicyProjectGraph.PathComparer).ToArray() }
            : this;
}

/// <summary>All evaluated frameworks of a project, including an empty list for a project with no framework.</summary>
/// <param name="ProjectPath">Absolute project path.</param>
/// <param name="CanBatch">Whether this single-target project supports the capture import and has no dependency overrides or custom targets that rewrite references.</param>
/// <param name="Contexts">Distinct inner builds in framework order.</param>
internal sealed record ProjectInventory(string ProjectPath, bool CanBatch, IReadOnlyList<ProjectEvaluationContext> Contexts)
{
    /// <summary>Whether custom targets can introduce dependencies invisible to evaluated ProjectReference items.</summary>
    /// <remarks>Conservatively true for command-line inventories that cannot inspect the target table.</remarks>
    public bool MayWriteReferences { get; init; }

    /// <summary>Whether the outer build can use NuGet's graph entry point for an ordering restore.</summary>
    /// <remarks>Keep individual project entry points when an authored or imported target could hook Restore.
    /// Command-line inventories cannot inspect targets and default to false.</remarks>
    public bool CanShareOrderingRestore { get; init; }

    /// <summary>Absolute restore and compiler output locations that must be exclusive to one project within a batch.</summary>
    /// <remarks>Includes discovery and explicit framework values. Projects evaluated individually need no shared path checks.</remarks>
    public string[] IntermediatePaths { get; init; } = [];

    /// <summary>Chooses the same inner builds for the shared inventory and SDK response-file queries.</summary>
    /// <param name="target">The initial TargetFramework value, possibly empty.</param>
    /// <param name="targets">The initial semicolon-delimited TargetFrameworks property, possibly empty.</param>
    /// <returns>Ordered frameworks and whether MSBuild can drop the framework when building this project as a reference.</returns>
    internal static (string[] Frameworks, bool SingleTarget) SelectFrameworks(string target, string targets)
    {
        var declared = targets.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        string[] frameworks = target.Length > 0 && declared.Length <= 1 ? [target] : declared;
        return (frameworks, declared.Length == 0 && target.Length > 0);
    }
}

/// <summary>Evaluates the repository's C# project inventory inside the selected SDK's MSBuild process.</summary>
/// <remarks>
/// Invoked by the path-policy driver only. A fresh collection shares SDK imports across projects without
/// loading MSBuild into the validator or executing the projects' build targets. Compiler capture still
/// supplies the authoritative source list for selected owners.
/// </remarks>
public sealed class PathPolicyInventoryTask : ITask
{
    /// <inheritdoc />
    public IBuildEngine BuildEngine { get; set; } = null!;

    /// <inheritdoc />
    public ITaskHost HostObject { get; set; } = null!;

    /// <summary>Gets or sets the run-owned JSON request for one configuration.</summary>
    [Required]
    public string Input { get; set; } = null!;

    /// <summary>Gets or sets the run-owned JSON output, written only after every project evaluates.</summary>
    [Required]
    public string Output { get; set; } = null!;

    /// <summary>Evaluates the ordered project list and reports the failing owner on an SDK error.</summary>
    /// <returns>True when the entire inventory was written, false for a project evaluation error.</returns>
    public bool Execute()
    {
        var request = JsonSerializer.Deserialize<PathPolicyInventoryRequest>(File.ReadAllText(Input))!;
        using var collection = CreateCollection(BuildEngine, batch: false);
        var projectSettings = new PathPolicyProjectSettings(request.DocsOverlayPath);
        var inventories = new List<ProjectInventory>();
        foreach (var project in request.Projects)
        {
            var relative = PathPolicyCompilerPaths.RelativePath(request.Root, project);
            try
            {
                var settings = projectSettings.InventorySettings(project, relative, request.Configuration);
                inventories.Add(Evaluate(collection, project, settings, request.IncludeSources, request.HasResponses));
            }
            catch (Microsoft.Build.Exceptions.InvalidProjectFileException exception)
            {
                BuildEngine.LogErrorEvent(new BuildErrorEventArgs(null, exception.ErrorCode, project,
                    exception.LineNumber, exception.ColumnNumber, 0, 0,
                    $"MSBuild item evaluation failed for '{relative}'. {exception.BaseMessage}", null, nameof(PathPolicyInventoryTask)));
                return false;
            }
        }

        File.WriteAllText(Output, JsonSerializer.Serialize(inventories));
        return true;
    }

    /// <summary>Retains the SDK's response-file globals for evaluation, with per-project settings taking precedence.</summary>
    /// <param name="engine">The SDK driver that has already parsed any automatic response files.</param>
    /// <param name="batch">Remove the traversal's explicit framework and capture hook for the unmodified discovery pass.</param>
    /// <returns>A fresh collection owned by the calling task. No global properties are persisted to disk.</returns>
    internal static ProjectCollection CreateCollection(IBuildEngine engine, bool batch)
    {
        var globals = new Dictionary<string, string>(((IBuildEngine6)engine).GetGlobalProperties(), StringComparer.OrdinalIgnoreCase);
        if (batch)
        {
            globals.Remove("TargetFramework");
            globals.Remove(PathPolicyMsBuild.CaptureImportProperty);
        }
        return new ProjectCollection(globals);
    }

    /// <summary>Inspects the default and explicit framework evaluations using a single pass's shared imports.</summary>
    /// <param name="collection">Fresh SDK collection for discovery or for the restored batch.</param>
    /// <param name="project">Absolute project path.</param>
    /// <param name="settings">The applicable build properties without an explicit framework.</param>
    /// <param name="includeSources">Only initial owner discovery requires the evaluated source paths.</param>
    /// <param name="hasResponses">Keep response-file owners and callers out of shared captures and ordering restores.</param>
    /// <returns>Frameworks, references and eligibility for shared compiler capture.</returns>
    internal static ProjectInventory Evaluate(ProjectCollection collection, string project, PathPolicyBuildSettings settings,
        bool includeSources, bool hasResponses = false)
    {
        // Share filesystem lookups and glob expansions only across this project's read-only
        // evaluations. A restore can introduce imports, references and generated files.
        var evaluation = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);
        var initial = Load(settings);
        var pinnedFramework = initial.GlobalProperties.ContainsKey("TargetFramework");
        var (frameworks, singleTarget) = ProjectInventory.SelectFrameworks(
            initial.GetPropertyValue("TargetFramework"), initial.GetPropertyValue("TargetFrameworks"));
        // Response switches belong to the entry project. Keep the conservative ordering
        // used by direct queries, including when a later restore introduces new targets.
        var writesReferences = hasResponses || HasCustomReferenceTarget(initial);
        var canBatch = singleTarget && !writesReferences && SupportsBatchCapture(initial);
        var intermediatePaths = new HashSet<string>(PathPolicyProjectGraph.PathComparer);
        if (canBatch)
            AddIntermediatePaths(initial, intermediatePaths);
        var contexts = new List<ProjectEvaluationContext>();
        foreach (var framework in frameworks)
        {
            var inner = settings with { TargetFramework = framework };
            // An automatic response file can pin the explicit framework during discovery.
            // Let the collection return the matching instance instead of registering it twice.
            var effective = pinnedFramework
                ? collection.LoadProject(project, inner.CaptureProperties(), toolsVersion: null)
                : Load(inner);
            writesReferences = writesReferences || HasCustomReferenceTarget(effective);
            canBatch = canBatch && !writesReferences && SupportsBatchCapture(effective);
            if (canBatch)
                AddIntermediatePaths(effective, intermediatePaths);
            var context = new ProjectEvaluationContext(framework, includeSources ? Paths(effective, "Compile").ToArray() : [],
                Paths(effective, "ProjectReference").ToArray())
            {
                StagedSources = includeSources
                    ? effective.GetItems(StagedFixtureSource.ItemName).Select(item => new StagedFixtureSource(
                        item.GetMetadataValue("FullPath"), item.HasMetadata("AssemblyName") ? item.GetMetadataValue("AssemblyName") : null)).ToArray()
                    : [],
            };
            contexts.Add(context.ReconcileReferences(Paths(initial, "ProjectReference"), singleTarget));
        }

        return new(project, canBatch, contexts)
        {
            MayWriteReferences = writesReferences,
            CanShareOrderingRestore = includeSources && canBatch && HasOnlySdkTargets(initial),
            IntermediatePaths = canBatch ? intermediatePaths.ToArray() : [],
        };

        Project Load(PathPolicyBuildSettings properties) => Project.FromFile(project, new ProjectOptions
        {
            ProjectCollection = collection,
            GlobalProperties = properties.CaptureProperties(),
            EvaluationContext = evaluation,
        });
    }

    // Ordering restore omits the explicit framework. Only this outer evaluation determines
    // whether a traversal would bypass an entry project's own Restore target or hooks.
    private static bool HasOnlySdkTargets(Project project)
    {
        var sdk = project.GetPropertyValue("MSBuildToolsPath");
        return project.Xml.Targets.Count == 0 && project.Xml.InitialTargets.Length == 0
            && project.Imports.All(import => import.ImportedProject.Targets.Count == 0 && import.ImportedProject.InitialTargets.Length == 0
                || PathPolicyCompilerPaths.IsContainedBy(sdk, import.ImportedProject.FullPath)
                // The SDK resolves installed workload manifests outside MSBuildToolsPath.
                || import.ImportingElement.Sdk == "Microsoft.NET.SDK.WorkloadManifestTargetsLocator"
                    && PathPolicyCompilerPaths.IsContainedBy(sdk, import.ImportingElement.ContainingProject.FullPath));
    }

    private static readonly string[] IntermediatePathProperties =
        ["ProjectAssetsFile", "IntermediateOutputPath", "MSBuildProjectExtensionsPath"];

    private static void AddIntermediatePaths(Project project, HashSet<string> paths)
    {
        // Authored MSBuild paths can be absolute or redirect outside the project with "..".
        foreach (var value in IntermediatePathProperties.Select(project.GetPropertyValue))
        {
            if (value.Length == 0)
                continue;
            var path = Path.GetFullPath(value.Replace('\\', Path.DirectorySeparatorChar), project.DirectoryPath);
            paths.Add(Path.TrimEndingDirectorySeparator(path));
        }
    }

    // MSBuild's task reads the first three directly from project items. Common targets
    // forward the Set* metadata as properties when building the reference.
    private static readonly string[] ReferencePropertyOverrides =
    [
        "Properties", "AdditionalProperties", "UndefineProperties",
        "SetConfiguration", "SetPlatform", "SetTargetFramework",
    ];

    // Two callers can produce different assemblies at the same output path. By the time
    // batch capture reads that path, only one caller's view of the dependency survives.
    private static bool SupportsBatchCapture(Project project) =>
        project.GetPropertyValue("UsingMicrosoftNETSdk") == "true"
        && !project.Imports.Any(import => import.ImportingElement.Project == PathPolicyMsBuild.CaptureImportReference)
        && !project.GetItems("ProjectReference").Any(OverridesReferenceProperties);

    // The effective target table includes imports. Inspect declarations without executing
    // targets or guessing whether their conditions will hold after restore. The SDK itself
    // adds transitive references and negotiates configurations for ordinary projects.
    private static bool HasCustomReferenceTarget(Project project)
    {
        var sdk = project.GetPropertyValue("MSBuildToolsPath");
        return project.Targets.Values.Any(target =>
            target.Children.Any(WritesReferences) && !PathPolicyCompilerPaths.IsContainedBy(sdk, target.Location.File));
    }

    // AssignProjectConfiguration and ResolveProjectReferences work on copies of ProjectReference.
    private static readonly HashSet<string> ReferenceItems = new(StringComparer.OrdinalIgnoreCase)
    {
        "ProjectReference", "ProjectReferenceWithConfiguration", "_ProjectReferenceWithConfiguration",
        "_MSBuildProjectReference", "_MSBuildProjectReferenceExistent",
    };

    private static bool WritesReferences(ProjectTargetInstanceChild child) => child switch
    {
        ProjectItemGroupTaskInstance group => group.Items.Any(item => ReferenceItems.Contains(item.ItemType)),
        ProjectTaskInstance task => task.Outputs.OfType<ProjectTaskOutputItemInstance>()
            .Any(output => ReferenceItems.Contains(output.ItemType)),
        _ => false,
    };

    private static bool OverridesReferenceProperties(ProjectItem reference)
    {
        if (reference.GetMetadataValue("SkipGetTargetFrameworkProperties").Equals("true", StringComparison.OrdinalIgnoreCase)
            || ReferencePropertyOverrides.Any(name => reference.GetMetadataValue(name).Length > 0))
            return true;

        // The Web SDK removes WebPublishProfileFile on every reference. Capture never
        // supplies a publish profile, so that removal alone cannot change a dependency.
        return reference.GetMetadataValue("GlobalPropertiesToRemove")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(name => !name.Equals("WebPublishProfileFile", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> Paths(Project project, string itemType) =>
        project.GetItems(itemType).Select(item => item.GetMetadataValue("FullPath"));
}

/// <summary>Inputs for checking the restored graph before a shared compiler build.</summary>
/// <param name="Settings">Global settings inherited from the traversal driver, including the owners' explicit framework.</param>
/// <param name="Dependencies">Known transitive dependencies of the proposed owners, excluding the owners themselves.</param>
/// <param name="IncludesNestedProjects">Whether this traversal can write generated files under another project's directory.</param>
internal sealed record PathPolicyBatchRequest(PathPolicyBuildSettings Settings, string[] Dependencies, bool IncludesNestedProjects)
{
    /// <summary>Gets the absolute request file in a single traversal's scratch directory.</summary>
    internal static string InputFile(string directory) => PathUtils.PathUnder(directory, "batch.json");

    /// <summary>Gets the path to the hook installed by the traversal driver.</summary>
    internal static string CaptureTargets(string directory) => PathUtils.PathUnder(directory, "capture.targets");

    /// <summary>Gets the file where the filter reports the batch decision.</summary>
    internal static string DecisionFile(string directory) => PathUtils.PathUnder(directory, "decision.json");
}

/// <summary>Result of checking one traversal after restore, before MSBuild can write compiler outputs.</summary>
/// <param name="BatchOwners">Absolute paths admitted to the shared build. Empty for an interrupted traversal.</param>
/// <param name="OwnersToIsolate">Callers removed from batch eligibility on replan. Empty for a completed traversal.</param>
internal sealed record PathPolicyBatchDecision(string[] BatchOwners, string[] OwnersToIsolate)
{
    /// <summary>A singleton uses the individual compiler path, both before and after restore.</summary>
    internal const int MinimumOwners = 2;

    /// <summary>Whether restore revealed unexamined dependencies or reference-writing targets and stopped compilation.</summary>
    internal bool RequiresReplan => OwnersToIsolate.Length > 0;

    /// <summary>Admits compatible owners only when at least two can share a build. Others load individually on demand.</summary>
    internal static PathPolicyBatchDecision Completed(string[] compatible) =>
        new(compatible.Length >= MinimumOwners ? compatible : [], []);

    /// <summary>Stops the entire build but isolates only the affected callers, keeping other owners eligible.</summary>
    /// <exception cref="InvalidOperationException">No caller was identified, so replanning cannot make progress.</exception>
    internal static PathPolicyBatchDecision Interrupted(string[] callers) =>
        callers.Length > 0 ? new([], callers)
            : throw new InvalidOperationException("The restored batch did not identify any owners to reschedule.");
}

/// <summary>Rechecks a proposed compiler batch after NuGet restore and before any owner builds.</summary>
/// <remarks>
/// Restore can enable new imports that change reference metadata or introduce targets. The traversal
/// driver calls this task in its Build target so the fresh collection sees those imports. The decision
/// identifies either the owners admitted to the build or the callers to isolate before replanning.
/// </remarks>
public sealed class PathPolicyBatchFilterTask : ITask
{
    /// <inheritdoc />
    public IBuildEngine BuildEngine { get; set; } = null!;

    /// <inheritdoc />
    public ITaskHost HostObject { get; set; } = null!;

    /// <summary>Gets or sets the run-owned directory containing batch.json and receiving decision.json.</summary>
    [Required]
    public string Directory { get; set; } = null!;

    /// <summary>Gets or sets the independent owner projects passed to restore, with absolute item paths.</summary>
    [Required]
    public ITaskItem[] Projects { get; set; } = [];

    /// <summary>Gets the projects to capture together, empty when fewer than two owners remain compatible.</summary>
    [Output]
    public ITaskItem[] CompatibleProjects { get; private set; } = [];

    /// <summary>Checks both framework evaluations of each owner and its dependencies without running their targets.</summary>
    /// <returns>True after writing the batch decision. Evaluation and I/O errors fail the build.</returns>
    public bool Execute()
    {
        var request = JsonSerializer.Deserialize<PathPolicyBatchRequest>(File.ReadAllText(PathPolicyBatchRequest.InputFile(Directory)))!;
        var owners = Projects.Select(item => item.ItemSpec).ToArray();
        var settings = request.Settings with { TargetFramework = null };
        using var collection = PathPolicyInventoryTask.CreateCollection(BuildEngine, batch: true);
        var graph = new PathPolicyProjectGraph(owners.Concat(request.Dependencies)
            .Select(path => PathPolicyInventoryTask.Evaluate(collection, path, settings, includeSources: false)));
        var decision = DecideBatch(request, owners, graph, collection);
        var admitted = decision.BatchOwners.ToHashSet(PathPolicyProjectGraph.PathComparer);
        CompatibleProjects = Projects.Where(item => admitted.Contains(item.ItemSpec)).ToArray();
        File.WriteAllText(PathPolicyBatchRequest.DecisionFile(Directory), JsonSerializer.Serialize(decision));
        return true;
    }

    private PathPolicyBatchDecision DecideBatch(PathPolicyBatchRequest request, string[] owners,
        PathPolicyProjectGraph graph, ProjectCollection collection)
    {
        var dependencies = request.Dependencies.ToHashSet(PathPolicyProjectGraph.PathComparer);
        // A new reference may point at an unexamined project or another owner in this batch.
        // Neither was checked as a dependency when the traversal was planned.
        var individual = graph.IndividualProjects(item => item.Contexts is not [var context]
                || (!dependencies.Contains(item.ProjectPath) && context.TargetFramework != request.Settings.TargetFramework)
                || context.ProjectReferences.Any(path => !dependencies.Contains(path)), CancellationToken.None);
        // A new dependency outside this traversal may enclose another owner's build outputs,
        // including through further references. Do not compile even the surviving owners yet.
        // A restored import can also introduce a target that creates references only at execution time.
        var reachable = graph.FindDependencies(owners, CancellationToken.None);
        reachable.UnionWith(owners);
        if (reachable.Any(path => !graph.Projects.TryGetValue(path, out var project)
                || request.IncludesNestedProjects && project.MayWriteReferences))
            return PathPolicyBatchDecision.Interrupted(owners.Where(individual.Contains).ToArray());

        var compatible = owners.Where(path => !individual.Contains(path)).ToArray();
        if (compatible.Length < PathPolicyBatchDecision.MinimumOwners)
            return PathPolicyBatchDecision.Completed(compatible);

        var targets = PathPolicyBatchRequest.CaptureTargets(Directory);
        var properties = request.Settings.CaptureProperties();
        // ProjectCollection parses import lists too. Match the driver's escaped global property.
        properties[PathPolicyMsBuild.CaptureImportProperty] = PathPolicyMsBuild.EscapePath(targets);
        return PathPolicyBatchDecision.Completed(compatible.Where(path =>
            ImportsCaptureTarget(collection.LoadProject(path, properties, toolsVersion: null), targets)).ToArray());
    }

    // TreatAsLocalProperty can replace the global hook with a missing optional import.
    // Check the actual target too, since a later import can redefine it.
    private static bool ImportsCaptureTarget(Project project, string targets) =>
        PathPolicyProjectGraph.PathComparer.Equals(project.GetPropertyValue(PathPolicyMsBuild.CaptureImportProperty), targets)
        && project.Targets.TryGetValue(PathPolicyMsBuild.CaptureTarget, out var target)
        && PathPolicyProjectGraph.PathComparer.Equals(target.Location.File, targets);
}
