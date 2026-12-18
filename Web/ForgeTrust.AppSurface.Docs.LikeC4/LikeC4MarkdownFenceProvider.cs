using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.ReleaseContracts;
using Microsoft.Extensions.Options;

namespace ForgeTrust.AppSurface.Docs.LikeC4;

internal sealed class LikeC4MarkdownFenceProvider(IOptionsMonitor<AppSurfaceDocsLikeC4Options> options)
    : IAppSurfaceDocsMarkdownFenceProvider
{
    private const int ManifestSchemaVersion = 1;
    private const int ViewerPayloadSchemaVersion = 1;
    private const long MaximumManifestBytes = 2_097_152;
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web);
    internal static readonly string PackageVersion = typeof(LikeC4MarkdownFenceProvider).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(attribute => attribute.Key == "AppSurfaceDocsLikeC4PackageVersion")
        .Value!;
    private readonly ConcurrentDictionary<string, ManifestCache> _manifests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string ManifestPath, string AssetId), ViewerAsset> _publishedAssets = new();

    public string Id => "likec4";

    public IReadOnlyCollection<string> Directives { get; } = Array.AsReadOnly(["likec4"]);

    public AppSurfaceDocsMarkdownFenceRenderResult Render(AppSurfaceDocsMarkdownFenceContext context)
    {
        var arguments = context.Arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (arguments.Length != 2)
        {
            return Error("invalid_reference",
                "A LikeC4 fence requires one project and one view.",
                "The opening fence does not have two identifiers.",
                "Use `:::likec4 PROJECT VIEW` and keep the caption between the fence delimiters.");
        }

        var projectName = arguments[0];
        var viewId = arguments[1];
        try
        {
            var manifestPath = ResolveManifestPath(context.Instance);
            var snapshot = _manifests.GetOrAdd(manifestPath, static path => new ManifestCache(path)).Read();
            if (!snapshot.Projects.TryGetValue(projectName, out var project))
            {
                return Error("unknown_project",
                    $"The LikeC4 project '{projectName}' is unavailable.",
                    "The generated manifest for this Docs instance has no project with that name.",
                    "Check the configured AppSurfaceDocsLikeC4Project name, then rebuild the consuming project.");
            }

            if (!project.Views.ContainsKey(viewId))
            {
                return Error("unknown_view",
                    $"The LikeC4 view '{viewId}' is unavailable in project '{projectName}'.",
                    "The built LikeC4 model does not declare that view ID.",
                    "Use a view ID from the model, then rebuild if the model changed.");
            }

            var asset = project.Asset;
            if (!File.Exists(asset.Path))
            {
                return Error("missing_viewer", "The LikeC4 viewer bundle is missing.",
                    "The generated manifest points to a viewer file that is unavailable.",
                    "Rebuild the consuming project or publish its full LikeC4 output.");
            }

            _publishedAssets[(manifestPath, asset.Id)] = asset;
            var payload = JsonSerializer.Serialize(
                new ViewerPayload(ViewerPayloadSchemaVersion, projectName, viewId), ManifestJson);
            return new AppSurfaceDocsMarkdownFenceRenderResult(
                new AppSurfaceDocsMarkdownFenceViewer { Payload = payload, AssetId = asset.Id },
                []);
        }
        catch (IncompatibleManifestException exception)
        {
            return Error(exception.Code, "The generated LikeC4 manifest is incompatible.", exception.Message,
                "Rebuild the consuming project with its installed ForgeTrust.AppSurface.Docs.LikeC4 package.");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return Error("manifest_unavailable", "The generated LikeC4 manifest could not be read.",
                $"The configured manifest was missing, invalid, or inaccessible ({exception.GetType().Name}).",
                "Run appsurface docs likec4 build in the consuming project, then check the instance's generated manifest path.");
        }
    }

    public async ValueTask<AppSurfaceDocsMarkdownFenceAssetContent?> GetAssetAsync(
        AppSurfaceDocsMarkdownFenceInstanceContext instance,
        string assetId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var manifestPath = ResolveManifestPath(instance);
        if (!_publishedAssets.TryGetValue((manifestPath, assetId), out var asset))
        {
            return null;
        }

        FileStream? stream = null;
        try
        {
            stream = File.OpenRead(asset.Path);
            var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
            if (!string.Equals(digest, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            stream.Position = 0;
            var content = new AppSurfaceDocsMarkdownFenceAssetContent(stream, "text/javascript");
            stream = null;
            return content;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (stream is not null)
            {
                await stream.DisposeAsync();
            }
        }
    }

    private string ResolveManifestPath(AppSurfaceDocsMarkdownFenceInstanceContext instance) =>
        Path.GetFullPath(
            options.Get(instance.Name).ManifestPath,
            AppContext.BaseDirectory);

    private static AppSurfaceDocsMarkdownFenceRenderResult Error(
        string code, string problem, string cause, string fix) =>
        new(null, [new(code, DocHarvestDiagnosticSeverity.Error, problem, cause, fix)]);

    private static byte[] ReadManifestBytes(string manifestPath)
    {
        using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var length = stream.Length;
        if (length > MaximumManifestBytes)
        {
            throw new InvalidDataException("The generated LikeC4 manifest exceeds its size limit.");
        }

        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
        {
            throw new InvalidDataException("The generated LikeC4 manifest changed while it was being read.");
        }

        return bytes;
    }

    private static ViewerSnapshot ReadManifest(string manifestPath, byte[] bytes)
    {
        var manifest = JsonSerializer.Deserialize<GeneratedManifest>(bytes, ManifestJson);
        if (manifest?.SchemaVersion != ManifestSchemaVersion)
        {
            throw new IncompatibleManifestException("manifest_schema", "The manifest uses an unsupported schema version.");
        }

        if (!string.Equals(manifest.PackageVersion, PackageVersion, StringComparison.OrdinalIgnoreCase))
        {
            throw new IncompatibleManifestException(
                "package_version", $"The manifest and installed LikeC4 integration package versions must both be '{PackageVersion}'.");
        }

        var root = Path.GetDirectoryName(manifestPath)!;
        if (manifest.Files is not { Length: > 0 } || manifest.Projects is not { Length: > 0 })
        {
            throw new InvalidDataException("The generated LikeC4 manifest has no projects or files.");
        }

        var assets = new Dictionary<string, ViewerAsset>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            if (file is null || !DocFenceModule.IsAssetId(file.AssetId)
                || file.Sha256 is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit)
                || string.IsNullOrWhiteSpace(file.Path) || !file.Path.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The generated LikeC4 manifest contains an invalid viewer entry.");
            }

            var path = PathUtils.PathUnder(root, file.Path.Split('/'));
            if (!assets.TryAdd(file.AssetId, new ViewerAsset(file.AssetId, path, digest)))
            {
                throw new InvalidDataException("The generated LikeC4 manifest contains a duplicate viewer ID.");
            }
        }

        var projects = new Dictionary<string, ViewerProject>(StringComparer.Ordinal);
        foreach (var project in manifest.Projects)
        {
            if (project is null || string.IsNullOrWhiteSpace(project.Name)
                || string.IsNullOrWhiteSpace(project.AssetId) || !assets.TryGetValue(project.AssetId, out var asset)
                || project.Views is not { Length: > 0 })
            {
                throw new InvalidDataException("The generated LikeC4 manifest contains an invalid project entry.");
            }

            var views = new Dictionary<string, GeneratedView>(StringComparer.Ordinal);
            foreach (var view in project.Views)
            {
                if (view is null || string.IsNullOrWhiteSpace(view.Id) || string.IsNullOrWhiteSpace(view.Type)
                    || !views.TryAdd(view.Id, view))
                {
                    throw new InvalidDataException("The generated LikeC4 manifest contains an invalid or duplicate view.");
                }
            }

            if (!projects.TryAdd(project.Name, new ViewerProject(asset, views)))
            {
                throw new InvalidDataException("The generated LikeC4 manifest contains a duplicate project name.");
            }
        }

        return new ViewerSnapshot(projects);
    }

    private sealed class ManifestCache(string path)
    {
        private readonly object _gate = new();
        private ViewerSnapshot? _snapshot;
        private byte[]? _bytes;

        /// <summary>
        /// Reads the current bounded manifest and reuses the parsed snapshot when its bytes are unchanged.
        /// </summary>
        /// <remarks>
        /// Reading through one file handle keeps an atomic replacement from mixing generations. File
        /// timestamps and lengths can match across replacements, so the bytes identify the snapshot.
        /// Failed reads or parsing leave the previous cached snapshot intact for a later retry.
        /// </remarks>
        internal ViewerSnapshot Read()
        {
            lock (_gate)
            {
                var bytes = ReadManifestBytes(path);
                if (_snapshot is null || _bytes is null || !bytes.AsSpan().SequenceEqual(_bytes))
                {
                    var snapshot = ReadManifest(path, bytes);
                    _snapshot = snapshot;
                    _bytes = bytes;
                }

                return _snapshot;
            }
        }
    }

    private sealed class IncompatibleManifestException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    private sealed record GeneratedManifest(int SchemaVersion, string? PackageVersion, GeneratedAsset?[]? Files, GeneratedProject?[]? Projects);
    private sealed record GeneratedAsset(string? Path, string? AssetId, string? Sha256);
    private sealed record GeneratedProject(string? Name, string? AssetId, GeneratedView?[]? Views);
    private sealed record GeneratedView(string? Id, string? Type, string? Variant);

    private sealed record ViewerAsset(string Id, string Path, string Sha256);
    private sealed record ViewerProject(ViewerAsset Asset, IReadOnlyDictionary<string, GeneratedView> Views);
    private sealed record ViewerSnapshot(IReadOnlyDictionary<string, ViewerProject> Projects);
    private sealed record ViewerPayload(int SchemaVersion, string ProjectName, string ViewId);
}
