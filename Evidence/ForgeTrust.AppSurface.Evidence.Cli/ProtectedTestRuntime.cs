using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>Validates the standard framework-dependent VSTest output used by the protected pilot.</summary>
internal static class ProtectedTestRuntime
{
    private const int MaxJsonBytes = 4 * 1024 * 1024;
    private const int MaxFiles = 8192;
    private const long MaxFileBytes = 128L * 1024 * 1024;
    private const long MaxTreeBytes = 1024L * 1024 * 1024;
    private const string Adapter = "xunit.runner.visualstudio.testadapter.dll";
    private const string FrameworkName = "Microsoft.NETCore.App";
    private static readonly Regex SafePart = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.+\-]*\z", RegexOptions.CultureInvariant);

    // Arguments are data passed after sh's $0. The runner supplies the pinned, immutable Linux SDK image.
    private const string ReadFramework = """
        set -eu
        base=/usr/share/dotnet/shared/Microsoft.NETCore.App
        version=$(for d in "$base/$1".*; do
            [ -d "$d" ] || continue
            v=${d##*/}
            case "$v" in *[!0-9.]*|*..*) continue;; esac
            printf '%s\n' "$v"
        done | sort -V | tail -n 1)
        [ -n "$version" ]
        dir="$base/$version"
        digest=$(sha256sum "$dir/Microsoft.NETCore.App.deps.json")
        printf '%s\n%s\n' "$version" "${digest%% *}"
        cat "$dir/Microsoft.NETCore.App.deps.json"
        """;

    private const string HashFrameworkFiles = """
        set -eu
        version=$1
        shift
        dir="/usr/share/dotnet/shared/Microsoft.NETCore.App/$version"
        for name do
            digest=$(sha256sum "$dir/$name")
            size=$(stat -c %s "$dir/$name")
            printf '%s %s %s\n' "${digest%% *}" "$size" "$name"
        done
        """;

    // Read bounded blocks so the host can check actual assembly identities in the pinned image.
    private const string ReadFrameworkBlocks = """
        set -eu
        version=$1
        shift
        dir="/usr/share/dotnet/shared/Microsoft.NETCore.App/$version"
        while [ "$#" -ge 2 ]; do
            name=$1
            block=$2
            shift 2
            printf '%s %s ' "$name" "$block"
            dd if="$dir/$name" bs=1048576 skip="$block" count=1 2>/dev/null | base64 -w 0
            printf '\n'
        done
        """;

    /// <summary>
    /// Validates the runtime configuration, dependency manifest, adapter and managed assembly references and returns
    /// a deterministic SHA-256 binding of the output and the selected pinned shared framework files.
    /// </summary>
    /// <param name="targetDirectory">Absolute host directory containing the sealed test output.</param>
    /// <param name="assemblyPath">Absolute path of the test assembly directly under the output directory.</param>
    /// <param name="framework">Single target framework, such as net10.0.</param>
    /// <param name="runShell">
    /// Executes the supplied /bin/sh arguments in the pinned read-only Linux ARM64 image with the fixed environment.
    /// It must fail on a nonzero exit, incomplete output or an output limit. Arguments must remain separate.
    /// </param>
    /// <param name="cancellationToken">Cancels shell operations and validation.</param>
    /// <returns>A lowercase hexadecimal SHA-256 digest independent of the host output directory name.</returns>
    /// <exception cref="InvalidDataException">The output or pinned framework cannot be resolved unambiguously.</exception>
    /// <remarks>
    /// The caller must seal and independently inventory the output, validate the native loader graph, and ensure
    /// trusted build provenance for the adapter. Only portable, single-framework output and standard probing are
    /// supported. The shell callback must use the same pinned image for discovery, execution and verification.
    /// </remarks>
    internal static async Task<string> ValidateAsync(
        string targetDirectory,
        string assemblyPath,
        string framework,
        Func<IReadOnlyList<string>, CancellationToken, Task<string>> runShell,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runShell);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            Require(framework is not null && Regex.IsMatch(framework, @"\Anet[1-9][0-9]?\.[0-9]\z", RegexOptions.CultureInvariant), "framework");
            Require(Path.IsPathFullyQualified(targetDirectory) && Path.IsPathFullyQualified(assemblyPath), "root");
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
            var assembly = Path.GetFullPath(assemblyPath);
            Require(string.Equals(Path.GetDirectoryName(assembly), root, StringComparison.Ordinal)
                && Path.GetExtension(assembly) == ".dll" && IsPart(Path.GetFileName(assembly)), "assembly path");

            var files = Inventory(root, cancellationToken);
            var manifest = ReadOutputManifest(files, Path.GetFileName(assembly), framework);
            var (identities, references) = ReadManagedIdentities(files, manifest, cancellationToken);
            var prefix = framework[3..];
            var frameworkOutput = await runShell(["-c", ReadFramework, "sh", prefix], cancellationToken);
            var (version, frameworkHash, frameworkAssemblies) = ParseFramework(frameworkOutput, prefix);
            var usedFramework = ResolveFrameworkReferences(identities, references, frameworkAssemblies);
            var frameworkHashes = await ReadFrameworkIdentities(
                version, usedFramework, frameworkAssemblies, references, runShell, cancellationToken);

            using var binding = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Add(binding, "protected-test-runtime-v1");
            Add(binding, framework);
            Add(binding, version);
            Add(binding, frameworkHash);
            foreach (var (name, hash) in frameworkHashes)
            {
                Add(binding, name);
                Add(binding, hash);
            }

            foreach (var (name, path) in files.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var stream = File.OpenRead(path);
                Add(binding, name);
                Add(binding, Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant());
            }

            return Convert.ToHexString(binding.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException
            or BadImageFormatException or ArgumentException or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException)
        {
            throw new InvalidDataException("Protected test runtime validation failed.");
        }
    }

    private static DependencyManifest ReadOutputManifest(
        IReadOnlyDictionary<string, string> files, string assemblyName, string framework)
    {
        var stem = Path.GetFileNameWithoutExtension(assemblyName);
        var depsName = stem + ".deps.json";
        var configName = stem + ".runtimeconfig.json";
        Require(files.ContainsKey(assemblyName) && files.ContainsKey(Adapter), "required files");
        Require(files.TryGetValue(depsName, out var depsPath), "required files");
        Require(files.TryGetValue(configName, out var configPath), "required files");

        foreach (var name in files.Keys)
        {
            Require(!name.EndsWith(".runtimeconfig.dev.json", StringComparison.OrdinalIgnoreCase)
                && (!name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase) || name == configName)
                && (!name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) || name == depsName)
                && (!name.EndsWith(".testadapter.dll", StringComparison.OrdinalIgnoreCase) || name == Adapter)
                && !name.EndsWith(".dll.config", StringComparison.OrdinalIgnoreCase), "extra loader configuration");
        }

        using var config = ReadJson(configPath);
        ValidateConfig(config.RootElement, framework);
        using var deps = ReadJson(depsPath);
        var manifest = ReadDependencies(deps.RootElement, framework, assemblyName, files);
        var managed = manifest.Managed;
        var native = manifest.Native;
        Require(managed.Contains(assemblyName) && managed.Contains("testhost.dll"), "test host");
        Require(managed.Add(Adapter), "adapter collision");

        foreach (var name in files.Keys.Where(n => n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
        {
            Require(managed.Contains(name) || native.Contains(name), "undeclared dll");
        }

        var nativeMagic = new byte[4];
        foreach (var path in native.Select(name => files[name]))
        {
            using var stream = File.OpenRead(path);
            Require(stream.ReadAtLeast(nativeMagic, nativeMagic.Length, throwOnEndOfStream: false) == nativeMagic.Length
                && nativeMagic.AsSpan().SequenceEqual(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' }), "native image");
        }

        return manifest;
    }

    private static (Dictionary<string, ManagedIdentity> Identities, List<ManagedIdentity> References) ReadManagedIdentities(
        IReadOnlyDictionary<string, string> files, DependencyManifest manifest, CancellationToken cancellationToken)
    {
        var identities = new Dictionary<string, ManagedIdentity>(StringComparer.OrdinalIgnoreCase);
        var references = new List<ManagedIdentity>();
        foreach (var name in manifest.Managed.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identity = ReadAssembly(files[name], references);
            Require(string.Equals(identity.Name, Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase),
                "assembly identity");
            var separator = name.LastIndexOf('/');
            var culture = separator < 0 ? "" : name[..separator];
            Require(identity.Culture == culture
                && (!manifest.DeclaredVersions.TryGetValue(name, out var declared) || identity.Version == declared),
                "assembly culture or version");
            var key = IdentityKey(identity.Name, identity.Culture);
            Require(identities.TryAdd(key, identity), "managed collision");
        }

        return (identities, references);
    }

    private static (string Version, string Hash, Dictionary<string, Version> Assemblies) ParseFramework(
        string frameworkOutput, string prefix)
    {
        Require(frameworkOutput is not null && frameworkOutput.Length <= MaxJsonBytes + 256, "framework output");
        var first = frameworkOutput.IndexOf('\n');
        var second = first < 0 ? -1 : frameworkOutput.IndexOf('\n', first + 1);
        Require(first > 0 && second > first, "framework header");
        var version = frameworkOutput[..first];
        var frameworkHash = frameworkOutput[(first + 1)..second];
        Require(Version.TryParse(version, out var parsed) && parsed.Build >= 0 && parsed.Revision < 0
            && version.StartsWith(prefix + ".", StringComparison.Ordinal) && TestBuildIdentity.IsDigest(frameworkHash), "framework version");
        using var frameworkDeps = ParseJson(Encoding.UTF8.GetBytes(frameworkOutput[(second + 1)..]));
        var frameworkAssemblies = ReadFrameworkAssemblies(frameworkDeps.RootElement, version);
        return (version, frameworkHash, frameworkAssemblies);
    }

    private static SortedSet<string> ResolveFrameworkReferences(
        IReadOnlyDictionary<string, ManagedIdentity> identities,
        IReadOnlyList<ManagedIdentity> references,
        IReadOnlyDictionary<string, Version> frameworkAssemblies)
    {
        Require(identities.Keys.All(key => !frameworkAssemblies.ContainsKey(key)), "framework assembly collision");
        var usedFramework = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var reference in references)
        {
            var key = IdentityKey(reference.Name, reference.Culture);
            if (identities.TryGetValue(key, out var local))
            {
                Require(!frameworkAssemblies.ContainsKey(key) && Compatible(reference, local), "ambiguous or incompatible managed reference");
            }
            else
            {
                Require(frameworkAssemblies.TryGetValue(key, out var available)
                    && reference.Culture.Length == 0 && reference.Version <= available!, "unresolved managed reference");
                usedFramework.Add(reference.Name + ".dll");
            }
        }

        return usedFramework;
    }

    private static Dictionary<string, string> Inventory(string root, CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        Require(Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0, "output root");
        pending.Push(root);
        long total = 0;
        var entries = 0;
        while (pending.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Require(++entries <= MaxFiles, "output size");
                var attributes = File.GetAttributes(path);
                Require((attributes & FileAttributes.ReparsePoint) == 0, "output link");
                var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                Require(IsAsset(relative) && names.Add(relative), "output name");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(path);
                    continue;
                }

                var length = new FileInfo(path).Length;
                Require(length <= MaxFileBytes && (total += length) <= MaxTreeBytes, "output size");
                files.Add(relative, PathUtils.PathUnder(root, relative.Split('/')));
            }
        }

        return files;
    }

    private static JsonDocument ReadJson(string path)
    {
        var info = new FileInfo(path);
        Require(info.Length <= MaxJsonBytes, "json size");
        return ParseJson(File.ReadAllBytes(path));
    }

    private static JsonDocument ParseJson(byte[] bytes)
    {
        Require(bytes.Length <= MaxJsonBytes, "json size");
        var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        try
        {
            ValidateUnique(document.RootElement);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static void ValidateUnique(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                Require(names.Add(property.Name), "duplicate json property");
                ValidateUnique(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                ValidateUnique(item);
            }
        }
    }

    private static void ValidateConfig(JsonElement root, string framework)
    {
        Only(root, "runtimeOptions");
        var options = root.GetProperty("runtimeOptions");
        Only(options, "tfm", "framework", "configProperties");
        Require(String(options, "tfm") == framework, "runtime framework");
        var shared = options.GetProperty("framework");
        Only(shared, "name", "version");
        Require(String(shared, "name") == FrameworkName && String(shared, "version") == framework[3..] + ".0",
            "runtime framework");
        if (options.TryGetProperty("configProperties", out var properties))
        {
            Require(properties.ValueKind == JsonValueKind.Object, "runtime properties");
            foreach (var property in properties.EnumerateObject())
            {
                var expected = property.Name switch
                {
                    "MSTest.EnableParentProcessQuery" => JsonValueKind.True,
                    "System.Reflection.Metadata.MetadataUpdater.IsSupported" => JsonValueKind.False,
                    "System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization" => JsonValueKind.False,
                    _ => JsonValueKind.Undefined
                };
                Require(expected != JsonValueKind.Undefined && property.Value.ValueKind == expected, "runtime property");
            }
        }
    }

    /// <summary>Assets declared by the application and checked against its sealed output directory.</summary>
    private sealed class DependencyManifest
    {
        internal HashSet<string> Managed { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> Native { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, Version> DeclaredVersions { get; } = new(StringComparer.Ordinal);

        /// <summary>Maps one asset to its output path, rejecting collisions across all libraries and kinds.</summary>
        internal string AddAsset(string kind, JsonProperty asset, IReadOnlyDictionary<string, string> files)
        {
            Require(IsAsset(asset.Name), "asset path");
            var parts = asset.Name.Split('/');
            var filename = parts[^1];
            string output;
            if (kind == "resources")
            {
                Only(asset.Value, "locale");
                var locale = String(asset.Value, "locale");
                Require(IsPart(locale) && parts.Length >= 2 && parts[^2] == locale
                    && filename.EndsWith(".resources.dll", StringComparison.Ordinal), "resource asset");
                output = locale + "/" + filename;
            }
            else
            {
                Only(asset.Value, "assemblyVersion", "fileVersion");
                Require(kind != "runtime" || filename.EndsWith(".dll", StringComparison.Ordinal), "runtime asset");
                output = filename;
                foreach (var property in asset.Value.EnumerateObject())
                {
                    Require(property.Value.ValueKind == JsonValueKind.String, "asset version");
                    Require(Version.TryParse(property.Value.GetString(), out var parsed)
                        && parsed.Revision >= 0, "asset version");
                    if (property.Name == "assemblyVersion")
                    {
                        Require(kind == "runtime" && DeclaredVersions.TryAdd(output, parsed!), "asset version");
                    }
                }
            }

            var set = kind == "native" ? Native : Managed;
            Require(files.ContainsKey(output) && set.Add(output)
                && !(kind == "native" ? Managed : Native).Contains(output), "missing or ambiguous asset");
            return output;
        }
    }

    private static DependencyManifest ReadDependencies(
        JsonElement root, string framework, string assemblyName, IReadOnlyDictionary<string, string> files)
    {
        Only(root, "runtimeTarget", "compilationOptions", "targets", "libraries");
        var target = root.GetProperty("runtimeTarget");
        Only(target, "name", "signature");
        var targetName = ".NETCoreApp,Version=v" + framework[3..];
        Require(String(target, "name") == targetName && String(target, "signature") == "", "runtime target");
        if (root.TryGetProperty("compilationOptions", out var compilation))
        {
            Require(compilation.ValueKind == JsonValueKind.Object && !compilation.EnumerateObject().Any(), "compilation options");
        }

        var targets = root.GetProperty("targets");
        Only(targets, targetName);
        var libraries = root.GetProperty("libraries");
        Require(libraries.ValueKind == JsonValueKind.Object, "libraries");
        var entries = targets.GetProperty(targetName);
        Require(entries.ValueKind == JsonValueKind.Object, "target entries");
        var keys = entries.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        Require(keys.Count > 0 && keys.Count <= MaxFiles
            && keys.SetEquals(libraries.EnumerateObject().Select(p => p.Name)), "library entries");
        var manifest = new DependencyManifest();
        var libraryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var edges = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? projectKey = null;
        var host = false;
        foreach (var entry in entries.EnumerateObject())
        {
            var key = entry.Name.Split('/');
            Require(key.Length == 2 && IsPart(key[0]) && IsPart(key[1]) && libraryNames.Add(key[0]), "library name");
            var type = ReadLibraryType(libraries.GetProperty(entry.Name), key[0], key[1]);
            edges.Add(entry.Name, ReadDependenciesOfLibrary(entry.Value, keys));

            foreach (var kind in new[] { "runtime", "native", "resources" })
            {
                if (!entry.Value.TryGetProperty(kind, out var assets))
                {
                    continue;
                }

                Require(assets.ValueKind == JsonValueKind.Object, "assets");
                foreach (var asset in assets.EnumerateObject())
                {
                    var output = manifest.AddAsset(kind, asset, files);
                    if (output == "testhost.dll")
                    {
                        Require(key[0] == "Microsoft.TestPlatform.TestHost" && type == "package", "test host origin");
                        host = true;
                    }

                    if (output == assemblyName)
                    {
                        Require(type == "project" && kind == "runtime", "test assembly origin");
                        projectKey = entry.Name;
                    }
                }
            }
        }

        Require(host && projectKey is not null, "test host or project");
        RequireReachableLibraries(projectKey!, edges);
        return manifest;
    }

    private static string ReadLibraryType(JsonElement metadata, string name, string versionText)
    {
        Only(metadata, "type", "serviceable", "sha512", "path", "hashPath");
        var type = String(metadata, "type");
        // A reviewed, copy-local assembly reference has no package entry. Its asset still has
        // to resolve in the sealed output and match the managed identity declared here.
        Require(type is "project" or "package" or "reference", "library type");
        Require(metadata.GetProperty("serviceable").ValueKind is JsonValueKind.True or JsonValueKind.False,
            "library metadata");
        var packageHash = String(metadata, "sha512");
        if (type == "package")
        {
            var package = name.ToLowerInvariant();
            var version = versionText.ToLowerInvariant();
            Require(String(metadata, "path") == package + "/" + version
                && String(metadata, "hashPath") == package + "." + version + ".nupkg.sha512"
                && packageHash.StartsWith("sha512-", StringComparison.Ordinal)
                && Convert.FromBase64String(packageHash[7..]).Length == 64, "package path or hash");
        }
        else
        {
            Require(packageHash == "" && !metadata.TryGetProperty("path", out _)
                && !metadata.TryGetProperty("hashPath", out _), "project path");
        }

        return type;
    }

    private static List<string> ReadDependenciesOfLibrary(JsonElement value, HashSet<string> keys)
    {
        var children = new List<string>();
        Only(value, "dependencies", "runtime", "native", "resources");
        if (value.TryGetProperty("dependencies", out var dependencies))
        {
            Require(dependencies.ValueKind == JsonValueKind.Object, "dependencies");
            foreach (var dependency in dependencies.EnumerateObject())
            {
                Require(IsPart(dependency.Name) && dependency.Value.ValueKind == JsonValueKind.String
                    && IsPart(dependency.Value.GetString()!) && keys.Contains(dependency.Name + "/" + dependency.Value.GetString()),
                    "dependency");
                children.Add(dependency.Name + "/" + dependency.Value.GetString());
            }
        }

        return children;
    }

    private static void RequireReachableLibraries(string projectKey, Dictionary<string, List<string>> edges)
    {
        var reached = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(projectKey);
        while (pending.TryPop(out var key))
        {
            if (reached.Add(key))
            {
                foreach (var child in edges[key])
                {
                    pending.Push(child);
                }
            }
        }

        Require(reached.Count == edges.Count, "unreachable library");
    }

    private static Dictionary<string, Version> ReadFrameworkAssemblies(JsonElement root, string version)
    {
        var target = String(root.GetProperty("runtimeTarget"), "name");
        Require(target == ".NETCoreApp,Version=v" + version[..version.LastIndexOf('.')] + "/linux-arm64", "framework target");
        var libraries = root.GetProperty("targets").GetProperty(target);
        Require(libraries.ValueKind == JsonValueKind.Object, "framework libraries");
        var result = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
        foreach (var library in libraries.EnumerateObject())
        {
            if (!library.Value.TryGetProperty("runtime", out var assets))
            {
                continue;
            }

            Require(assets.ValueKind == JsonValueKind.Object, "framework assets");
            foreach (var asset in assets.EnumerateObject())
            {
                Require(IsPart(asset.Name) && asset.Name.EndsWith(".dll", StringComparison.Ordinal)
                    && Version.TryParse(String(asset.Value, "assemblyVersion"), out var assemblyVersion)
                    && result.TryAdd(Path.GetFileNameWithoutExtension(asset.Name), assemblyVersion), "framework assembly");
            }
        }

        Require(result.Count > 0, "empty framework");
        return result;
    }

    private static async Task<SortedDictionary<string, string>> ReadFrameworkIdentities(
        string version, SortedSet<string> names, Dictionary<string, Version> versions,
        List<ManagedIdentity> references, Func<IReadOnlyList<string>, CancellationToken, Task<string>> runShell,
        CancellationToken cancellationToken)
    {
        const int blockSize = 1024 * 1024;
        const int maxAssemblySize = 32 * blockSize;
        const long maxTotalSize = 128L * blockSize;
        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (names.Count == 0)
        {
            return hashes;
        }

        var args = new List<string> { "-c", HashFrameworkFiles, "sh", version };
        args.AddRange(names);
        var output = await runShell(args, cancellationToken);
        Require(output is not null && output.Length <= MaxFiles * 400, "framework hashes");
        var sizes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        long total = 0;
        foreach (var parts in output!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static line => line.Split(' ')))
        {
            Require(parts.Length == 3 && TestBuildIdentity.IsDigest(parts[0]) && names.Contains(parts[2]), "framework hash");
            Require(int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                && length is > 0 and <= maxAssemblySize, "framework hash");
            Require(hashes.TryAdd(parts[2], parts[0]) && sizes.TryAdd(parts[2], length)
                && (total += length) <= maxTotalSize, "framework size");
        }

        Require(hashes.Count == names.Count, "missing framework hash");
        var buffers = sizes.ToDictionary(p => p.Key, p => new MemoryStream(p.Value), StringComparer.Ordinal);
        try
        {
            var blocks = sizes.SelectMany(file => Enumerable.Range(0, (file.Value + blockSize - 1) / blockSize)
                .Select(index => (
                    Name: file.Key,
                    Index: index.ToString(CultureInfo.InvariantCulture),
                    Length: Math.Min(blockSize, file.Value - index * blockSize)))).ToArray();
            // Pack small facade assemblies together while keeping even a full encoded batch below 5 MiB.
            for (var offset = 0; offset < blocks.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var start = offset;
                var budget = 3 * blockSize;
                while (offset < blocks.Length && offset - start < 128)
                {
                    budget -= blocks[offset].Length;
                    if (budget < 0)
                        break;
                    offset++;
                }
                var batch = blocks[start..offset];
                var readArgs = new List<string> { "-c", ReadFrameworkBlocks, "sh", version };
                foreach (var block in batch)
                {
                    readArgs.Add(block.Name);
                    readArgs.Add(block.Index);
                }

                var encoded = await runShell(readArgs, cancellationToken);
                Require(encoded is not null && encoded.Length <= 5 * blockSize, "framework blocks");
                var lines = encoded!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Require(lines.Length == batch.Length, "framework blocks");
                for (var i = 0; i < batch.Length; i++)
                {
                    var parts = lines[i].Split(' ');
                    var block = batch[i];
                    Require(parts.Length == 3 && parts[0] == block.Name && parts[1] == block.Index, "framework block identity");
                    var bytes = Convert.FromBase64String(parts[2]);
                    Require(bytes.Length == block.Length, "framework block size");
                    buffers[block.Name].Write(bytes);
                }
            }

            var actual = new Dictionary<string, ManagedIdentity>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, buffer) in buffers)
            {
                buffer.Position = 0;
                var digest = Convert.ToHexString(SHA256.HashData(buffer)).ToLowerInvariant();
                Require(digest == hashes[name], "framework block digest");
                buffer.Position = 0;
                var identity = ReadAssembly(buffer, null);
                var stem = Path.GetFileNameWithoutExtension(name);
                Require(identity.Name == stem && identity.Culture.Length == 0
                    && versions.TryGetValue(stem, out var declared) && identity.Version == declared,
                    "framework assembly identity");
                actual.Add(stem, identity);
            }

            foreach (var reference in references.Where(static reference => reference.Culture.Length == 0))
            {
                if (actual.TryGetValue(reference.Name, out var identity))
                {
                    Require(Compatible(reference, identity), "incompatible framework reference");
                }
            }

            return hashes;
        }
        finally
        {
            foreach (var buffer in buffers.Values)
            {
                buffer.Dispose();
            }
        }
    }

    private sealed record ManagedIdentity(string Name, string Culture, Version Version, string Token);

    private static ManagedIdentity ReadAssembly(string path, List<ManagedIdentity> references)
    {
        using var stream = File.OpenRead(path);
        return ReadAssembly(stream, references);
    }

    private static ManagedIdentity ReadAssembly(Stream stream, List<ManagedIdentity>? references)
    {
        using var pe = new PEReader(stream);
        Require(pe.HasMetadata, "managed metadata");
        if (references is not null)
        {
            var header = pe.PEHeaders.CorHeader;
            var machine = pe.PEHeaders.CoffHeader.Machine;
            Require(header is not null && (header.Flags & CorFlags.ILOnly) != 0
                && (header.Flags & (CorFlags.Requires32Bit | CorFlags.Prefers32Bit | CorFlags.NativeEntryPoint)) == 0
                && header.ManagedNativeHeaderDirectory.Size == 0
                && machine is Machine.I386 or Machine.Arm64, "managed image format");
        }

        var reader = pe.GetMetadataReader();
        Require(reader.IsAssembly, "assembly metadata");
        var definition = reader.GetAssemblyDefinition();
        var identity = new ManagedIdentity(reader.GetString(definition.Name), reader.GetString(definition.Culture),
            definition.Version, Token(reader.GetBlobBytes(definition.PublicKey), true));
        Require(IsPart(identity.Name) && (identity.Culture.Length == 0 || IsPart(identity.Culture)), "managed identity");
        if (references is null)
        {
            return identity;
        }

        foreach (var handle in reader.AssemblyReferences)
        {
            Require(references.Count < MaxFiles * 128, "managed references");
            var reference = reader.GetAssemblyReference(handle);
            var name = reader.GetString(reference.Name);
            var culture = reader.GetString(reference.Culture);
            Require(IsPart(name) && (culture.Length == 0 || IsPart(culture)), "managed reference");
            references.Add(new ManagedIdentity(name, culture, reference.Version,
                Token(reader.GetBlobBytes(reference.PublicKeyOrToken), (reference.Flags & AssemblyFlags.PublicKey) != 0)));
        }

        return identity;
    }

    private static string Token(byte[] key, bool fullKey)
    {
        if (key.Length == 0)
        {
            return "";
        }

        if (!fullKey)
        {
            Require(key.Length == 8, "public key token");
            return Convert.ToHexString(key).ToLowerInvariant();
        }

        var hash = SHA1.HashData(key);
        return Convert.ToHexString(hash[^8..].Reverse().ToArray()).ToLowerInvariant();
    }

    private static bool Compatible(ManagedIdentity reference, ManagedIdentity actual) =>
        reference.Version <= actual.Version && reference.Token == actual.Token;

    private static string IdentityKey(string name, string culture) => culture.Length == 0 ? name : culture + "/" + name;

    private static string String(JsonElement element, string property)
    {
        var value = element.GetProperty(property);
        Require(value.ValueKind == JsonValueKind.String, "json string");
        return value.GetString()!;
    }

    private static void Only(JsonElement element, params string[] allowed)
    {
        Require(element.ValueKind == JsonValueKind.Object
            && element.EnumerateObject().All(p => allowed.Contains(p.Name, StringComparer.Ordinal)), "json properties");
    }

    private static bool IsPart(string value) => value.Length is > 0 and <= 255 && value is not "." and not ".." && SafePart.IsMatch(value);

    private static bool IsAsset(string value) => value.Length is > 0 and <= 512 && value.Split('/').All(IsPart);

    private static void Add(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        hash.AppendData(Encoding.ASCII.GetBytes(bytes.Length.ToString(CultureInfo.InvariantCulture) + ":"));
        hash.AppendData(bytes);
    }

    private static void Require([DoesNotReturnIf(false)] bool condition, string reason)
    {
        if (!condition)
        {
            throw new InvalidDataException("Protected test runtime rejected " + reason + ".");
        }
    }
}
