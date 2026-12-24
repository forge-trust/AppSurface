using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Framework;

namespace ForgeTrust.AppSurface.PackageIndex;

/// <summary>
/// SDK entry point for package discovery. Shares imported files within one command without executing
/// project targets or retaining evaluations across commands. Invoked only by the package index driver.
/// </summary>
public sealed class PackageMetadataTask : ITask
{
    /// <inheritdoc />
    public IBuildEngine BuildEngine { get; set; } = null!;

    /// <inheritdoc />
    public ITaskHost HostObject { get; set; } = null!;

    /// <summary>Metadata carrying the SDK startup directory exactly as supplied by MSBuild.</summary>
    internal const string RootMetadata = "RepositoryRoot";

    /// <summary>Gets or sets the private JSON inventory item with ordered repository-relative project paths.</summary>
    /// <remarks>
    /// MSBuild binds the item as <see cref="ITaskItem"/>. Read its <c>RepositoryRoot</c> metadata through
    /// <see cref="ITaskItem2.GetMetadataValueEscaped"/> because the SDK startup directory is already literal.
    /// This preserves percent sequences and the working directory a direct query sees through a symlink.
    /// </remarks>
    [Required]
    public ITaskItem Input { get; set; } = null!;

    /// <summary>Gets or sets the file for the complete ordered JSON response.</summary>
    [Required]
    public string Output { get; set; } = null!;

    /// <summary>Evaluates properties and package dependency edges in the same shape as an SDK query.</summary>
    /// <returns>True after writing all results. An invalid project fails the task with its SDK diagnostic.</returns>
    public bool Execute()
    {
        var root = ((ITaskItem2)Input).GetMetadataValueEscaped(RootMetadata);
        var projects = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Input.ItemSpec))!;
        using var collection = new ProjectCollection(new Dictionary<string, string>(
            ((IBuildEngine6)BuildEngine).GetGlobalProperties(), StringComparer.OrdinalIgnoreCase));
        var names = DotNetProjectMetadataProvider.PropertyNames.Split(',');
        var rows = projects.Select(relative =>
        {
            var project = collection.LoadProject(PathUtils.PathUnder(root, relative));
            return new
            {
                Project = relative,
                Properties = names.ToDictionary(name => name, project.GetPropertyValue),
                Items = new
                {
                    ProjectReference = project.GetItems("ProjectReference").Select(item => new
                    {
                        FullPath = item.GetMetadataValue("FullPath"),
                        ReferenceOutputAssembly = item.GetMetadataValue("ReferenceOutputAssembly")
                    })
                }
            };
        });

        File.WriteAllText(Output, JsonSerializer.Serialize(rows));
        return true;
    }
}
