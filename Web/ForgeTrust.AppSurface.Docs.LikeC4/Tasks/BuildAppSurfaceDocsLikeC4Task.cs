using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace ForgeTrust.AppSurface.Docs.LikeC4.Tasks;

/// <summary>Builds and registers the generated LikeC4 viewer content for an MSBuild project.</summary>
public sealed class BuildAppSurfaceDocsLikeC4Task : Microsoft.Build.Utilities.Task, ICancelableTask
{
    private readonly CancellationTokenSource _cancellation = new();

    /// <summary>Gets the maximum time allowed for the generator process.</summary>
    /// <remarks>
    /// Defaults to 30 minutes. Tests can initialize a shorter deadline to exercise timeout handling.
    /// The process tree is terminated when the limit expires. Use <see cref="Timeout.InfiniteTimeSpan"/>
    /// to disable the deadline.
    /// </remarks>
    internal TimeSpan GenerationTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Gets or sets the consuming project's directory.</summary>
    [Required]
    public string ProjectDirectory { get; set; } = string.Empty;

    /// <summary>Gets or sets the project-specific root for generated manifests and immutable generations.</summary>
    /// <remarks>
    /// The output and toolchain cache roots must stay outside scanned parts of every configured LikeC4 model
    /// workspace. The output or cache root may be inside an excluded <c>.git</c>, <c>bin</c>,
    /// <c>node_modules</c>, or <c>obj</c> subtree. Other overlaps are reported with diagnostic ASLC4B003 and both
    /// paths. Interrupted private staging data is recovered by a later build while holding the matching lock.
    /// Published generations remain available to readers.
    /// </remarks>
    [Required]
    public string OutputRoot { get; set; } = string.Empty;

    /// <summary>Gets or sets the shared root used for the locked npm toolchain cache.</summary>
    [Required]
    public string CacheRoot { get; set; } = string.Empty;

    /// <summary>Gets or sets the package or source-tree directory containing the generator assets.</summary>
    [Required]
    public string AssetsDirectory { get; set; } = string.Empty;

    /// <summary>Gets or sets the Node.js executable used to run the generator.</summary>
    [Required]
    public string NodePath { get; set; } = "node";

    /// <summary>Gets or sets the npm executable used to restore the locked toolchain.</summary>
    [Required]
    public string NpmPath { get; set; } = "npm";

    /// <summary>Gets or sets the exact AppSurface Docs LikeC4 integration package version.</summary>
    [Required]
    public string PackageVersion { get; set; } = string.Empty;

    /// <summary>Gets or sets the consuming project's build configuration.</summary>
    [Required]
    public string Configuration { get; set; } = string.Empty;

    /// <summary>Gets or sets the consuming project's target framework.</summary>
    [Required]
    public string TargetFramework { get; set; } = string.Empty;

    /// <summary>Gets or sets the publish-relative manifest path.</summary>
    [Required]
    public string PublishedManifestPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the configured LikeC4 model workspaces and their Docs project keys.</summary>
    [Required]
    public ITaskItem[] Projects { get; set; } = [];

    /// <summary>Gets the generated manifest and asset files to add to the consuming project's content items.</summary>
    [Output]
    public ITaskItem[] GeneratedContent { get; private set; } = [];

    /// <inheritdoc />
    public void Cancel() => _cancellation.Cancel();

    /// <inheritdoc />
    public override bool Execute()
    {
        try
        {
            _cancellation.Token.ThrowIfCancellationRequested();
            var projectDirectory = Path.GetFullPath(ProjectDirectory);
            var outputRoot = Path.GetFullPath(OutputRoot, projectDirectory);
            var cacheRoot = Path.GetFullPath(CacheRoot);
            var assetsDirectory = Path.GetFullPath(AssetsDirectory);
            var scriptPath = PathUtils.PathUnder(assetsDirectory, "scripts", "build.mjs");
            var projectRoots = Projects.Select(item => new BuildProject(
                item.ItemSpec,
                item.GetMetadata("Name"),
                item.GetMetadata("Project"))).ToArray();

            Directory.CreateDirectory(outputRoot);
            var requestDirectory = PathUtils.PathUnder(outputRoot, ".requests");
            Directory.CreateDirectory(requestDirectory);
            var requestId = Guid.NewGuid().ToString("N");
            var requestPath = PathUtils.PathUnder(requestDirectory, $"{requestId}.json");
            var resultPath = PathUtils.PathUnder(requestDirectory, $"{requestId}.result.json");

            try
            {
                var request = new BuildRequest(
                    projectDirectory,
                    outputRoot,
                    cacheRoot,
                    projectRoots,
                    PackageVersion,
                    Configuration,
                    TargetFramework,
                    NpmPath,
                    resultPath);
                File.WriteAllText(
                    requestPath,
                    JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

                if (!RunGenerator(scriptPath, projectDirectory, requestPath))
                {
                    return false;
                }

                GeneratedContent = CreateGeneratedContent(outputRoot, resultPath, PublishedManifestPath);
                return true;
            }
            finally
            {
                File.Delete(requestPath);
                File.Delete(resultPath);
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            Log.LogMessage(MessageImportance.Normal, "The LikeC4 build was canceled.");
            return false;
        }
        catch (Win32Exception exception)
        {
            Log.LogError("ASLC4B001: The LikeC4 build process could not be started. Fix: Set AppSurfaceDocsLikeC4NodePath to a supported Node.js executable. {0}", exception.Message);
            return false;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or JsonException
            or KeyNotFoundException
            or InvalidOperationException
            or ArgumentException
            or NotSupportedException)
        {
            Log.LogErrorFromException(exception, showStackTrace: false, showDetail: false, file: null);
            return false;
        }
    }

    private bool RunGenerator(string scriptPath, string projectDirectory, string requestPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = NodePath,
            WorkingDirectory = projectDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.ArgumentList.Add("--request");
        startInfo.ArgumentList.Add(requestPath);

        using var process = Process.Start(startInfo) ??
            throw new Win32Exception("The LikeC4 build process could not be started.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
        deadline.CancelAfter(GenerationTimeout);
        var standardOutput = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var standardError = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            process.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
            System.Threading.Tasks.Task.WhenAll(standardOutput, standardError).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // The child exited while cancellation was being handled.
            }

            process.WaitForExit();
            if (_cancellation.IsCancellationRequested)
            {
                throw new OperationCanceledException(_cancellation.Token);
            }

            Log.LogError("ASLC4B002: LikeC4 generation exceeded the {0:g} build limit. Fix: Check the model and npm registry connectivity, then retry BuildAppSurfaceDocsLikeC4.", GenerationTimeout);
            return false;
        }

        _cancellation.Token.ThrowIfCancellationRequested();

        var output = standardOutput.GetAwaiter().GetResult();
        var error = standardError.GetAwaiter().GetResult();
        foreach (var line in output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))
        {
            Log.LogMessage(MessageImportance.Low, "LikeC4: {0}", line);
        }

        if (process.ExitCode != 0)
        {
            Log.LogError("ASLC4B003: LikeC4 generation failed with exit code {0}. {1}", process.ExitCode, Limit(error));
            return false;
        }

        return true;
    }

    private static ITaskItem[] CreateGeneratedContent(string outputRoot, string resultPath, string publishedManifestPath)
    {
        if (!File.Exists(resultPath))
        {
            throw new InvalidDataException("The LikeC4 generator completed without writing its manifest.");
        }

        using var result = JsonDocument.Parse(File.ReadAllText(resultPath));
        var generationDirectory = result.RootElement.GetProperty("generationDirectory").GetString();
        if (string.IsNullOrWhiteSpace(generationDirectory))
        {
            throw new InvalidDataException("The LikeC4 manifest has no generation directory.");
        }

        var generationRoot = PathUtils.PathUnder(outputRoot, generationDirectory);
        var manifestPath = PathUtils.PathUnder(generationRoot, "manifest.json");
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var manifest = document.RootElement;
        if (manifest.GetProperty("generationDirectory").GetString() != generationDirectory)
        {
            throw new InvalidDataException("The LikeC4 manifest snapshot does not match its generation.");
        }

        var publishedManifest = PathUtils.PathUnder(outputRoot, publishedManifestPath);
        var targetRoot = Path.GetDirectoryName(publishedManifest)!;
        var output = new List<ITaskItem>
        {
            CreateContentItem(manifestPath, NormalizeTargetPath(Path.GetRelativePath(outputRoot, publishedManifest)))
        };

        foreach (var file in manifest.GetProperty("files").EnumerateArray())
        {
            var relativePath = file.GetProperty("path").GetString();
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                throw new InvalidDataException("A generated LikeC4 file entry has no relative path.");
            }

            var fullPath = PathUtils.PathUnder(generationRoot, relativePath);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException("A generated LikeC4 asset listed in the manifest is missing.", fullPath);
            }

            var targetPath = PathUtils.PathUnder(targetRoot, relativePath);
            var publishRelativePath = Path.GetRelativePath(outputRoot, targetPath);
            output.Add(CreateContentItem(fullPath, NormalizeTargetPath(publishRelativePath)));
        }

        return output.ToArray();
    }

    private static ITaskItem CreateContentItem(string path, string targetPath)
    {
        var item = new TaskItem(path);
        item.SetMetadata("TargetPath", targetPath);
        item.SetMetadata("CopyToOutputDirectory", "PreserveNewest");
        item.SetMetadata("CopyToPublishDirectory", "PreserveNewest");
        item.SetMetadata("Pack", "false");
        item.SetMetadata("Visible", "false");
        return item;
    }

    private static string NormalizeTargetPath(string path) =>
        path.Replace('\\', '/').TrimStart('/');

    private static string Limit(string value)
    {
        const int maximumLength = 4000;
        var trimmed = value.Trim();
        return trimmed.Length <= maximumLength ? trimmed : trimmed[^maximumLength..];
    }

    private sealed record BuildProject(string Path, string Name, string Project);

    private sealed record BuildRequest(
        string ProjectDirectory,
        string OutputRoot,
        string CacheRoot,
        BuildProject[] Projects,
        string PackageVersion,
        string Configuration,
        string TargetFramework,
        string NpmPath,
        string ResultPath);
}
