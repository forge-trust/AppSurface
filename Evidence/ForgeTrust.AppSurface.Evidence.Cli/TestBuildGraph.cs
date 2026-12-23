using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>
/// Checks the actual single-target Release graph in the sealed SDK. A clean pre-restore evaluation
/// and each post-restore evaluation must select the same physical project, outputs and references.
/// </summary>
internal static class TestBuildGraph
{
    private const string Properties = "MSBuildProjectFullPath,TargetFramework,TargetFrameworks,TargetPath,"
        + "BaseIntermediateOutputPath,IntermediateOutputPath,MSBuildProjectExtensionsPath,BaseOutputPath,"
        + "OutputPath,Configuration,NETCoreSdkVersion,MSBuildSDKsPath,IsTestProject,TestingPlatformDotnetTestSupport,"
        + "VSTestTestAdapterPath,VSTestSetting,RunSettingsFilePath,VSTestTaskAssemblyFile,VSTestConsolePath,"
        + "VSTestCLIRunSettings,VSTestTestCaseFilter,RuntimeIdentifier,RunSettingsFile,TargetPlatformIdentifier";

    /// <summary>Returns project roots with unambiguous mount points. Shared directories stay read-only.</summary>
    /// <remarks>
    /// A checkout can contain unrelated projects sharing a folder. Never give that folder writable
    /// outputs. Reject it here if selected, or during evaluation if reached through a reference.
    /// </remarks>
    internal static string[] Directories(IEnumerable<TestBuildFile> files, string project)
    {
        var projects = files.Select(f => f.Path).Where(path => Path.GetExtension(path) is ".csproj" or ".fsproj" or ".vbproj").ToArray();
        var directories = projects.Select(DirectoryOf)
            .GroupBy(directory => directory, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .Select(group => group.Key)
            .ToArray();
        if (!projects.Contains(project, StringComparer.Ordinal) || projects.Length > 256
            || !directories.Contains(DirectoryOf(project), StringComparer.Ordinal))
            throw new InvalidDataException("Missing project or shared build directories.");
        return directories;
    }

    /// <summary>Normalizes a project file at the repository root to the current directory.</summary>
    internal static string DirectoryOf(string project) => Path.GetDirectoryName(project) is { Length: > 0 } path ? path : ".";

    /// <summary>Returns the exact mount points excluded from the immutable source inventory.</summary>
    internal static HashSet<string> Mounts(IEnumerable<string> directories) =>
        directories.SelectMany(directory => new[] { "bin", "obj" }.Select(name =>
            Path.GetRelativePath("/src", PathUtils.PathUnder("/src", directory, name)))).ToHashSet(StringComparer.Ordinal);

    /// <summary>Queries the selected project and its transitive references without running a build target.</summary>
    internal static async Task<TestBuildTarget[]> EvaluateAsync(string project, IReadOnlyList<string> directories,
        bool restored, Func<string, string[], Task<ChildProcessResult>> evaluate)
    {
        var targets = new List<TestBuildTarget>();
        var pending = new Queue<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        pending.Enqueue(project);
        while (pending.TryDequeue(out var path))
        {
            if (!seen.Add(path))
                continue;
            var directory = DirectoryOf(path);
            if (!directories.Contains(directory, StringComparer.Ordinal))
                throw new InvalidDataException("Unbound project directory.");
            var response = await evaluate(directory, ["msbuild", Path.GetFileName(path), "-p:Configuration=Release",
                "-getProperty:" + Properties, "-getItem:ProjectReference", "--disable-build-servers", "-nodeReuse:false", "-tl:off", "--nologo"])
                .ConfigureAwait(false);
            if (!response.Started || response.OutputIncomplete || response.ExitCode != 0)
                throw new InvalidDataException("Project evaluation failed.");
            var target = Parse(response.StandardOutput, path, restored && path == project);
            targets.Add(target);
            foreach (var reference in target.References)
                pending.Enqueue(reference);
        }
        return targets.ToArray();
    }

    /// <summary>Accepts only the stock SDK layout, runner and unambiguous project references.</summary>
    internal static TestBuildTarget Parse(string json, string project, bool requireTestProject)
    {
        using var document = JsonDocument.Parse(json);
        var properties = document.RootElement.GetProperty("Properties");
        string Read(string name) => properties.GetProperty(name).GetString() ?? throw new InvalidDataException("Missing property.");
        string PathValue(string name) => Read(name).Replace('\\', '/').TrimEnd('/');
        var path = PathUtils.PathUnder("/src", project);
        var directory = Path.GetDirectoryName(path)!;
        var framework = Read("TargetFramework");
        var sdk = Read("NETCoreSdkVersion");
        var sdkRoot = PathUtils.PathUnder("/usr/share/dotnet/sdk", sdk);
        var output = PathUtils.PathUnder(directory, "bin", "Release", framework);
        var intermediate = PathUtils.PathUnder(directory, "obj", "Release", framework);
        var target = Read("TargetPath");
        var task = Read("VSTestTaskAssemblyFile");
        var console = Read("VSTestConsolePath");
        if (!Version.TryParse(sdk, out _) || !framework.StartsWith("net", StringComparison.Ordinal)
            || !Version.TryParse(framework[3..], out _) || Read("Configuration") != "Release"
            || Read("MSBuildProjectFullPath") != path || Read("TargetFrameworks").Length != 0
            || Read("MSBuildSDKsPath") != PathUtils.PathUnder(sdkRoot, "Sdks")
            || PathValue("BaseIntermediateOutputPath") != "obj" || PathValue("BaseOutputPath") != "bin"
            || PathValue("MSBuildProjectExtensionsPath") != PathUtils.PathUnder(directory, "obj")
            || PathValue("IntermediateOutputPath") != Path.GetRelativePath(directory, intermediate)
            || PathValue("OutputPath") != Path.GetRelativePath(directory, output)
            || Path.GetDirectoryName(target) != output || !target.EndsWith(".dll", StringComparison.Ordinal)
            || (requireTestProject && !Read("IsTestProject").Equals("true", StringComparison.OrdinalIgnoreCase))
            || Read("TestingPlatformDotnetTestSupport") is not ("" or "false" or "False")
            || task != "Microsoft.TestPlatform.Build.dll"
            || (console.Length > 0 && PathValue("VSTestConsolePath") != PathUtils.PathUnder(sdkRoot, "vstest.console.dll"))
            || new[] { "VSTestTestAdapterPath", "VSTestSetting", "RunSettingsFilePath", "VSTestCLIRunSettings",
                "VSTestTestCaseFilter", "RuntimeIdentifier", "RunSettingsFile", "TargetPlatformIdentifier" }.Any(name => Read(name).Length > 0))
            throw new InvalidDataException("Unsupported project or runner layout.");

        var references = document.RootElement.GetProperty("Items").GetProperty("ProjectReference")
            .EnumerateArray().Select(item =>
            {
                var fullPath = item.GetProperty("FullPath").GetString() ?? throw new InvalidDataException("Project reference missing.");
                var relative = Path.GetRelativePath("/src", fullPath);
                if (PathUtils.PathUnder("/src", relative) != fullPath)
                    throw new InvalidDataException("External project reference.");
                return relative;
            }).Order(StringComparer.Ordinal).ToArray();
        return new(project, framework, Path.GetRelativePath("/src", target),
            Path.GetRelativePath("/src", intermediate), sdk, references);
    }
}
