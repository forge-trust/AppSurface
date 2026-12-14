using System.Text.Json;
using Microsoft.Build.Evaluation;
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
/// <param name="CanBatch">Whether a plain SDK build can capture this project without overriding an existing import or selecting an inner build.</param>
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
                inventories.Add(Evaluate(collection, project, relative, request.Configuration));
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

    private static ProjectInventory Evaluate(ProjectCollection collection, string project, string relative, string configuration)
    {
        var settings = PathPolicyBuildSettings.ForCapture(project, relative, configuration);
        var initial = collection.LoadProject(project, settings.CaptureProperties(), toolsVersion: null);
        var (frameworks, singleTarget) = ProjectInventory.SelectFrameworks(
            initial.GetPropertyValue("TargetFramework"), initial.GetPropertyValue("TargetFrameworks"));
        var canBatch = singleTarget && SupportsCaptureImport(initial);
        var contexts = new List<ProjectEvaluationContext>();
        foreach (var framework in frameworks)
        {
            var inner = settings with { TargetFramework = framework };
            var effective = collection.LoadProject(project, inner.CaptureProperties(), toolsVersion: null);
            canBatch = canBatch && SupportsCaptureImport(effective);
            var context = new ProjectEvaluationContext(framework, Paths(effective, "Compile").ToArray(),
                Paths(effective, "ProjectReference").ToArray());
            contexts.Add(context.ReconcileReferences(Paths(initial, "ProjectReference"), singleTarget));
        }

        return new(project, canBatch, contexts);
    }

    private static bool SupportsCaptureImport(Project project) =>
        project.GetPropertyValue("UsingMicrosoftNETSdk") == "true"
        && !project.Imports.Any(import => import.ImportingElement.Project == "$(CustomAfterMicrosoftCommonTargets)");

    private static IEnumerable<string> Paths(Project project, string itemType) =>
        project.GetItems(itemType).Select(item => item.GetMetadataValue("FullPath"));
}
