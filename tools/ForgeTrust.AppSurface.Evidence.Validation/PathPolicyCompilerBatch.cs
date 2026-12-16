using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;
using Microsoft.Build.Framework;
using Microsoft.CodeAnalysis;

namespace ForgeTrust.AppSurface.Evidence.Validation;

internal static partial class PathPolicyCompilation
{
    // A traversal build lets MSBuild schedule shared project references once. Each selected
    // project returns the arguments from its own Build, including targets that run after Build.
    private static async Task LoadProjectBatchesAsync(CompilerWorkspace workspace, IReadOnlyList<ProjectSelection> selections,
        IReadOnlyDictionary<string, ProjectInventory> inventories,
        Dictionary<(string Project, string Framework), LoadedProjectContext> loaded, CancellationToken cancellationToken)
    {
        // Debug and Release can be building concurrently on the same runner.
        var nodes = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        foreach (var (settings, group) in SelectCompatibleBatches(workspace, selections, inventories, cancellationToken))
        {
            var dependencies = FindDependencies(group, inventories, cancellationToken).Where(inventories.ContainsKey).ToArray();
            var request = new PathPolicyBatchRequest(settings, dependencies);
            var (directory, driver, targets) = await WriteBatchBuildFilesAsync(workspace.ScratchRoot, group, request, cancellationToken)
                .ConfigureAwait(false);
            var arguments = settings.CaptureArguments(driver);
            arguments.AddRange(["-nologo", "-v:q", $"-m:{nodes}", "-p:CustomAfterMicrosoftCommonTargets=" + targets]);
            var start = PackedProofProcess.CreateStartInfo(workspace.Dotnet, arguments, workspace.SnapshotRoot);
            start.Environment["PathPolicyValidator"] = typeof(PathPolicyCompilation).Assembly.Location;

            // MSBuild appends the absolute project path to compiler errors.
            var stage = new SdkStage(StageName("batch", group[0].Owner.ToString()), CompilationTimeout,
                "SDK compiler-context acquisition", workspace.Configuration,
                ResolveOwner: detail => group.FirstOrDefault(item => detail.Contains(item.ProjectPath, StringComparison.Ordinal))
                    ?.Owner.ToString());
            await RunSdkAsync(stage, start, workspace.LogDirectory, cancellationToken).ConfigureAwait(false);
            await ReadBatchCapturesAsync(workspace, directory, group, loaded, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Groups compatible owners, leaving singletons and custom dependency graphs to individual capture.</summary>
    private static IEnumerable<(PathPolicyBuildSettings Settings, ProjectSelection[] Projects)> SelectCompatibleBatches(
        CompilerWorkspace workspace, IReadOnlyList<ProjectSelection> selections,
        IReadOnlyDictionary<string, ProjectInventory> inventories, CancellationToken cancellationToken)
    {
        // The capture import is a global property. Keep it out of the entire build graph
        // of any owner that relies on its own import or has a nonstandard build context.
        var individual = inventories.Values.Where(item => !item.CanBatch
                || PathPolicyFixtureFeed.GetPackageFamily(RelativePath(workspace.SnapshotRoot, item.ProjectPath)) is not null)
            .Select(item => item.ProjectPath).ToHashSet(PathComparer);
        ExpandReferencingProjects(inventories.Values, individual, cancellationToken);
        var groups = selections.Where(item => !individual.Contains(item.ProjectPath))
            .GroupBy(item => PathPolicyBuildSettings.ForCapture(item.ProjectPath, item.Owner.EntryPath,
                workspace.Configuration, item.TargetFramework));
        foreach (var group in groups)
        {
            // A reference can drop TargetFramework before early imports. Running the same project as
            // an explicit owner in that build could overwrite the assembly consumed by its callers.
            var remaining = group.ToArray();
            while (remaining.Length > 1)
            {
                var dependencies = FindDependencies(remaining, inventories, cancellationToken);
                var roots = remaining.Where(item => !dependencies.Contains(item.ProjectPath)).ToArray();
                if (roots.Length == 0)
                    break; // Leave cycles to the SDK's individual build diagnostics.
                if (roots.Length > 1)
                    yield return (group.Key, roots);
                remaining = remaining.Where(item => dependencies.Contains(item.ProjectPath)).ToArray();
            }
        }
    }

    // Walk through unselected projects too. A selected dependency can be several references away.
    private static HashSet<string> FindDependencies(IEnumerable<ProjectSelection> selections,
        IReadOnlyDictionary<string, ProjectInventory> inventories, CancellationToken cancellationToken)
    {
        var dependencies = new HashSet<string>(PathComparer);
        var pending = new Queue<string>(selections.Select(item => item.ProjectPath));
        while (pending.TryDequeue(out var path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!inventories.TryGetValue(path, out var inventory))
                continue;
            foreach (var reference in inventory.Contexts.SelectMany(context => context.ProjectReferences))
                if (dependencies.Add(reference))
                    pending.Enqueue(reference);
        }
        return dependencies;
    }

    /// <summary>Writes a traversal driver for independent owners and a capture import that preserves native reference negotiation.</summary>
    /// <returns>The fresh response directory and the absolute paths of both generated files.</returns>
    private static async Task<(string Directory, string Driver, string Targets)> WriteBatchBuildFilesAsync(
        string scratchRoot, IEnumerable<ProjectSelection> group, PathPolicyBatchRequest request, CancellationToken cancellationToken)
    {
        // The caller can reuse scratch for a warm build. Never consume a prior capture.
        var directory = Directory.CreateDirectory(PathUtils.PathUnder(scratchRoot, Guid.NewGuid().ToString("N"))).FullName;
        var driver = PathUtils.PathUnder(directory, "build.proj");
        var targets = PathUtils.PathUnder(directory, "capture.targets");
        await File.WriteAllTextAsync(PathPolicyBatchRequest.InputFile(directory), JsonSerializer.Serialize(request), cancellationToken);
        var projects = group.Select(item => EscapeItem(item.ProjectPath)).ToArray();
        var traversal = new XElement("Project",
            new XElement("Import", new XAttribute("Project", "$(MSBuildToolsPath)/NuGet.targets")),
            new XElement("UsingTask", new XAttribute("TaskName", typeof(PathPolicyBatchFilterTask).FullName!),
                new XAttribute("AssemblyFile", "$(PathPolicyValidator)")),
            new XElement("ItemGroup", projects.Select(project => new XElement("RestoreGraphProjectInputItems",
                new XAttribute("Include", project)))),
            new XElement("Target", new XAttribute("Name", "Build"),
                new XElement(nameof(PathPolicyBatchFilterTask), new XAttribute("Projects", "@(RestoreGraphProjectInputItems)"),
                    new XAttribute("Directory", "$(MSBuildThisFileDirectory)"),
                    new XElement("Output", new XAttribute("TaskParameter", nameof(PathPolicyBatchFilterTask.CompatibleProjects)),
                        new XAttribute("ItemName", "_PathPolicyProjects"))),
                new XElement("MSBuild", new XAttribute("Projects", "@(_PathPolicyProjects)"),
                    new XAttribute("Targets", "PathPolicyCapture"), new XAttribute("BuildInParallel", "true"))));
        await File.WriteAllTextAsync(driver, traversal.ToString(), cancellationToken);
        await File.WriteAllTextAsync(targets, """
            <Project>
              <UsingTask TaskName="ForgeTrust.AppSurface.Evidence.Validation.PathPolicyCaptureTask"
                         AssemblyFile="$(PathPolicyValidator)" />
              <Target Name="PathPolicyCapture" DependsOnTargets="Build">
                <PathPolicyCaptureTask ProjectPath="$(MSBuildProjectFullPath)" Directory="$(MSBuildThisFileDirectory)"
                    Framework="$(TargetFramework)" IsTest="$(IsTestProject)" Arguments="@(CscCommandLineArgs)"
                    Generated="$(CompilerGeneratedFilesOutputPath)" Packages="$(NuGetPackageRoot)" />
              </Target>
            </Project>
            """, cancellationToken);
        return (directory, driver, targets);
    }

    /// <summary>Loads responses for owners that remained compatible after restore. Empty arguments request individual recapture.</summary>
    private static async Task ReadBatchCapturesAsync(CompilerWorkspace workspace, string directory,
        IEnumerable<ProjectSelection> group, Dictionary<(string Project, string Framework), LoadedProjectContext> loaded,
        CancellationToken cancellationToken)
    {
        var excluded = JsonSerializer.Deserialize<string[]>(
            await File.ReadAllTextAsync(PathPolicyBatchRequest.ExclusionsFile(directory), cancellationToken))!.ToHashSet(PathComparer);
        // Share metadata only while reading this completed build. A later build may
        // overwrite a reference at the same path, and aliases must stay owner-specific.
        var references = new Dictionary<(string, MetadataReferenceProperties), MetadataReference>();
        foreach (var selection in group)
        {
            if (excluded.Contains(selection.ProjectPath))
                continue;
            var file = CaptureFile(directory, selection.ProjectPath, selection.TargetFramework);
            if (!File.Exists(file))
                throw new InvalidOperationException($"SDK returned no compiler response for '{selection.Owner}'.");
            var capture = JsonSerializer.Deserialize<CompilerCapture>(await File.ReadAllTextAsync(file, cancellationToken))!;
            // An incremental build may not have run CoreCompile. Leave these projects to
            // the ordinary per-owner capture, which can force a fresh compiler invocation.
            if (capture.CompilerArguments.Count > 0)
                loaded.Add((selection.ProjectPath, selection.TargetFramework),
                    await CreateLoadedContextAsync(workspace, selection.Owner, capture, selection.ProjectPath, cancellationToken, references));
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
