using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Inputs for one SDK inventory pass over a single immutable snapshot and configuration.</summary>
/// <param name="Root">Absolute snapshot root used to identify standalone consumer projects.</param>
/// <param name="Configuration">Build configuration shared by all evaluations.</param>
/// <param name="Projects">Ordered absolute paths of the projects to evaluate, including projects outside the solution.</param>
internal sealed record PathPolicyInventoryRequest(string Root, string Configuration, IReadOnlyCollection<string> Projects);

/// <summary>Evaluated items for a single target framework before any build targets run.</summary>
/// <param name="TargetFramework">Framework used for compiler capture.</param>
/// <param name="CompilePaths">Absolute paths of the evaluated Compile items, including links.</param>
/// <param name="ProjectReferences">Dependencies visible when built directly or as a single-target project reference.</param>
internal sealed record ProjectEvaluationContext(string TargetFramework, string[] CompilePaths, string[] ProjectReferences)
{
    /// <summary>Preserves dependencies that MSBuild sees only when it drops the explicit framework on a reference.</summary>
    /// <param name="initialReferences">References from discovery before setting TargetFramework.</param>
    /// <param name="singleTarget">Whether the project declares only TargetFramework, as determined by <see cref="ProjectInventory.SelectFrameworks"/>.</param>
    /// <returns>The explicit framework's sources and references, including initial dependencies only for single-target builds.</returns>
    internal ProjectEvaluationContext ReconcileReferences(IEnumerable<string> initialReferences, bool singleTarget) =>
        singleTarget
            ? this with { ProjectReferences = ProjectReferences.Union(initialReferences, PathPolicyCompilation.PathComparer).ToArray() }
            : this;
}

/// <summary>All evaluated frameworks of a project, including an empty list for a project with no framework.</summary>
/// <param name="ProjectPath">Absolute project path.</param>
/// <param name="CanBatch">Whether this single-target project supports the capture import and has no dependency overrides or custom targets that rewrite references.</param>
/// <param name="Contexts">Distinct inner builds in framework order.</param>
internal sealed record ProjectInventory(string ProjectPath, bool CanBatch, IReadOnlyList<ProjectEvaluationContext> Contexts)
{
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
        using var collection = new ProjectCollection();
        var inventories = new List<ProjectInventory>();
        foreach (var project in request.Projects)
        {
            var relative = Path.GetRelativePath(request.Root, project).Replace(Path.DirectorySeparatorChar, '/');
            try
            {
                var settings = PathPolicyBuildSettings.ForCapture(project, relative, request.Configuration);
                inventories.Add(Evaluate(collection, project, settings, includeSources: true));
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

    /// <summary>Inspects the default and explicit framework evaluations using a single pass's shared imports.</summary>
    /// <param name="collection">Fresh SDK collection for discovery or for the restored batch.</param>
    /// <param name="project">Absolute project path.</param>
    /// <param name="settings">The applicable build properties without an explicit framework.</param>
    /// <param name="includeSources">Only initial owner discovery requires the evaluated source paths.</param>
    /// <returns>Frameworks, references and eligibility for shared compiler capture.</returns>
    internal static ProjectInventory Evaluate(ProjectCollection collection, string project, PathPolicyBuildSettings settings,
        bool includeSources)
    {
        var initial = collection.LoadProject(project, settings.CaptureProperties(), toolsVersion: null);
        var (frameworks, singleTarget) = ProjectInventory.SelectFrameworks(
            initial.GetPropertyValue("TargetFramework"), initial.GetPropertyValue("TargetFrameworks"));
        var canBatch = singleTarget && SupportsBatchCapture(initial);
        var contexts = new List<ProjectEvaluationContext>();
        foreach (var framework in frameworks)
        {
            var inner = settings with { TargetFramework = framework };
            var effective = collection.LoadProject(project, inner.CaptureProperties(), toolsVersion: null);
            canBatch = canBatch && SupportsBatchCapture(effective);
            var context = new ProjectEvaluationContext(framework, includeSources ? Paths(effective, "Compile").ToArray() : [],
                Paths(effective, "ProjectReference").ToArray());
            contexts.Add(context.ReconcileReferences(Paths(initial, "ProjectReference"), singleTarget));
        }

        return new(project, canBatch, contexts);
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
        && !project.Imports.Any(import => import.ImportingElement.Project == "$(CustomAfterMicrosoftCommonTargets)")
        && !project.GetItems("ProjectReference").Any(OverridesReferenceProperties)
        && !HasCustomReferenceTarget(project);

    // The effective target table includes imports. Inspect declarations without executing
    // targets or guessing whether their conditions will hold after restore. The SDK itself
    // adds transitive references and negotiates configurations for ordinary projects.
    private static bool HasCustomReferenceTarget(Project project)
    {
        var sdk = project.GetPropertyValue("MSBuildToolsPath");
        return project.Targets.Values.Any(target =>
            target.Children.Any(WritesReferences) && !PathPolicyCompilation.IsContainedBy(sdk, target.Location.File));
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
internal sealed record PathPolicyBatchRequest(PathPolicyBuildSettings Settings, string[] Dependencies)
{
    /// <summary>Gets the absolute request file in a single traversal's scratch directory.</summary>
    internal static string InputFile(string directory) => PathUtils.PathUnder(directory, "batch.json");

    /// <summary>Gets the absolute file listing owners that require individual compilation after restore.</summary>
    internal static string ExclusionsFile(string directory) => PathUtils.PathUnder(directory, "excluded.json");
}

/// <summary>Rechecks a proposed compiler batch after NuGet restore and before any owner builds.</summary>
/// <remarks>
/// Restore can enable new imports that change reference metadata or introduce targets. The traversal
/// driver calls this task in its Build target so the fresh collection sees those imports. Owners left
/// out of the shared build are recorded explicitly for individual capture by the validator.
/// </remarks>
public sealed class PathPolicyBatchFilterTask : ITask
{
    /// <inheritdoc />
    public IBuildEngine BuildEngine { get; set; } = null!;

    /// <inheritdoc />
    public ITaskHost HostObject { get; set; } = null!;

    /// <summary>Gets or sets the run-owned directory containing batch.json and receiving excluded.json.</summary>
    [Required]
    public string Directory { get; set; } = null!;

    /// <summary>Gets or sets the independent owner projects passed to restore, with absolute item paths.</summary>
    [Required]
    public ITaskItem[] Projects { get; set; } = [];

    /// <summary>Gets the projects to capture together, empty when fewer than two owners remain compatible.</summary>
    [Output]
    public ITaskItem[] CompatibleProjects { get; private set; } = [];

    /// <summary>Checks both framework evaluations of each owner and its dependencies without running their targets.</summary>
    /// <returns>True after writing the exclusions. Evaluation and I/O errors fail the build.</returns>
    public bool Execute()
    {
        var request = JsonSerializer.Deserialize<PathPolicyBatchRequest>(File.ReadAllText(PathPolicyBatchRequest.InputFile(Directory)))!;
        var dependencies = request.Dependencies.ToHashSet(PathPolicyCompilation.PathComparer);
        var settings = request.Settings with { TargetFramework = null };
        using var collection = new ProjectCollection();
        var inventories = Projects.Select(item => item.ItemSpec).Concat(dependencies)
            .Select(path => PathPolicyInventoryTask.Evaluate(collection, path, settings, includeSources: false)).ToArray();

        // A new reference may point at an unexamined project or another owner in this batch.
        // Neither was checked as a dependency when the traversal was planned.
        var individual = inventories.Where(item => !item.CanBatch || item.Contexts is not [var context]
                || (!dependencies.Contains(item.ProjectPath) && context.TargetFramework != request.Settings.TargetFramework)
                || context.ProjectReferences.Any(path => !dependencies.Contains(path)))
            .Select(item => item.ProjectPath).ToHashSet(PathPolicyCompilation.PathComparer);
        PathPolicyCompilation.ExpandReferencingProjects(inventories, individual, CancellationToken.None);
        var compatible = Projects.Where(item => !individual.Contains(item.ItemSpec)).ToArray();
        CompatibleProjects = compatible.Length > 1 ? compatible : [];
        var excluded = Projects.Except(CompatibleProjects).Select(item => item.ItemSpec);
        File.WriteAllText(PathPolicyBatchRequest.ExclusionsFile(Directory), JsonSerializer.Serialize(excluded));
        return true;
    }
}
