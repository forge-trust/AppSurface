using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.PackageIndex;

internal sealed partial class DotNetProjectMetadataProvider
{
    /// <summary>Property projection shared by single-project queries and the SDK-hosted metadata task.</summary>
    internal const string PropertyNames =
        "PackageId,TargetFramework,TargetFrameworks,IsPackable,PackAsTool,PackageType,OutputType";

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, PackageProjectMetadata>> LoadMetadataAsync(
        string repositoryRoot,
        IReadOnlyList<string> candidateProjects,
        CancellationToken cancellationToken)
    {
        var metadata = new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in PackageProjectBatch.Group(repositoryRoot, candidateProjects, path => path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (group.Count == 1)
            {
                metadata.Add(group[0], await GetMetadataAsync(repositoryRoot, group[0], cancellationToken));
                continue;
            }

            foreach (var entry in await EvaluateBatchAsync(repositoryRoot, group, cancellationToken))
            {
                metadata.Add(entry.ProjectPath, entry);
            }
        }

        return metadata;
    }

    private async Task<IReadOnlyList<PackageProjectMetadata>> EvaluateBatchAsync(
        string root, IReadOnlyList<string> projects, CancellationToken cancellationToken)
    {
        var scratch = Directory.CreateTempSubdirectory("appsurface-package-metadata-");
        try
        {
            var driver = PathUtils.PathUnder(scratch.FullName, "metadata.proj");
            var input = PathUtils.PathUnder(scratch.FullName, "input.json");
            var output = PathUtils.PathUnder(scratch.FullName, "output.json");
            var task = new XElement(nameof(PackageMetadataTask),
                new XAttribute(nameof(PackageMetadataTask.Root), "$(MSBuildStartupDirectory)"),
                new XAttribute(nameof(PackageMetadataTask.Input), PackageProjectBatch.EscapePath(input)),
                new XAttribute(nameof(PackageMetadataTask.Output), PackageProjectBatch.EscapePath(output)));
            await File.WriteAllTextAsync(driver, $"""
                <Project>
                  <UsingTask TaskName="{typeof(PackageMetadataTask).FullName}" AssemblyFile="$(AppSurfacePackageTaskAssembly)" />
                  <Target Name="EvaluatePackages">{task}</Target>
                </Project>
                """, cancellationToken);
            await File.WriteAllTextAsync(input,
                JsonSerializer.Serialize(projects), cancellationToken);
            await _commandRunner.RunAsync(new CommandRunRequest(
                "dotnet", ["msbuild", driver, "-nologo", "-verbosity:quiet", "-target:EvaluatePackages"],
                root, "dotnet msbuild", "package projects", "evaluate", "evaluating", DefaultProcessTimeoutMilliseconds,
                Environment: new Dictionary<string, string?>
                {
                    ["AppSurfacePackageTaskAssembly"] = typeof(PackageMetadataTask).Assembly.Location
                },
                IncludeStandardOutputOnFailure: true), cancellationToken);

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(output, cancellationToken));
            var rows = document.RootElement.EnumerateArray();
            if (!projects.SequenceEqual(rows.Select(row => row.GetProperty("Project").GetString()), StringComparer.Ordinal))
            {
                throw new PackageIndexException("MSBuild returned an incomplete or reordered package inventory.");
            }

            return rows.Select((row, index) => ParseMetadataJson(projects[index], row.GetRawText())).ToArray();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or IOException)
        {
            throw new PackageIndexException($"Could not read the MSBuild package inventory: {ex.Message}");
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }
}
