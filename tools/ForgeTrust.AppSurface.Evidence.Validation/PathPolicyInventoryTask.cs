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
/// <param name="ProjectReferences">Absolute paths of project dependencies in this framework.</param>
internal sealed record ProjectEvaluationContext(string TargetFramework, string[] CompilePaths, string[] ProjectReferences);

/// <summary>All evaluated frameworks of a project, including an empty list for a project with no framework.</summary>
/// <param name="ProjectPath">Absolute project path.</param>
/// <param name="CanBatch">Whether a plain SDK build can capture this project without overriding an existing import or selecting an inner build.</param>
/// <param name="Contexts">Distinct inner builds in framework order.</param>
internal sealed record ProjectInventory(string ProjectPath, bool CanBatch, IReadOnlyList<ProjectEvaluationContext> Contexts);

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

    /// <summary>Identifies consumer templates that must opt out of repository build imports in both discovery and capture.</summary>
    internal static bool IsStandaloneConsumer(string project) =>
        project.StartsWith("tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/consumer/", StringComparison.Ordinal);

    private static ProjectInventory Evaluate(ProjectCollection collection, string project, string relative, string configuration)
    {
        var properties = new Dictionary<string, string> { ["Configuration"] = configuration };
        if (IsStandaloneConsumer(relative))
        {
            properties["ImportDirectoryBuildProps"] = "false";
            properties["ImportDirectoryBuildTargets"] = "false";
        }

        var initial = collection.LoadProject(project, properties, toolsVersion: null);
        var target = initial.GetPropertyValue("TargetFramework");
        var targets = initial.GetPropertyValue("TargetFrameworks")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var contexts = new List<ProjectEvaluationContext>();
        if (targets.Length > 1 || target.Length == 0 && targets.Length > 0)
        {
            foreach (var framework in targets)
            {
                properties["TargetFramework"] = framework;
                contexts.Add(ReadItems(collection.LoadProject(project, properties, toolsVersion: null), framework));
            }
        }
        else if (target.Length > 0)
            contexts.Add(ReadItems(initial, target));

        var canBatch = targets.Length == 0 && initial.GetPropertyValue("UsingMicrosoftNETSdk") == "true"
            && !initial.Imports.Any(import => import.ImportingElement.Project == "$(CustomAfterMicrosoftCommonTargets)");
        return new(project, canBatch, contexts);
    }

    private static ProjectEvaluationContext ReadItems(Project project, string framework)
    {
        return new(framework, Paths("Compile"), Paths("ProjectReference"));

        string[] Paths(string itemType) => project.GetItems(itemType)
            .Select(item => item.GetMetadataValue("FullPath")).ToArray();
    }
}
