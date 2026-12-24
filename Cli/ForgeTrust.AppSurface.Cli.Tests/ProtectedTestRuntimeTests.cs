using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Exercises the protected runtime contract with small managed assemblies and a pinned-image shell double.</summary>
public sealed class ProtectedTestRuntimeTests
{
    [Fact]
    public async Task ValidateAsync_AcceptsStandardRuntimePropertiesAndCyclicDependencies()
    {
        using var fixture = new Fixture();
        var configPath = TestPathUtils.PathUnder(fixture.Root, "Tests.runtimeconfig.json");
        var config = JsonNode.Parse(File.ReadAllText(configPath))!;
        config["runtimeOptions"]!["configProperties"] = new JsonObject
        {
            ["MSTest.EnableParentProcessQuery"] = true,
            ["System.Reflection.Metadata.MetadataUpdater.IsSupported"] = false,
            ["System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization"] = false
        };
        File.WriteAllText(configPath, config.ToJsonString());

        var depsPath = TestPathUtils.PathUnder(fixture.Root, "Tests.deps.json");
        var deps = JsonNode.Parse(File.ReadAllText(depsPath))!;
        deps["targets"]![".NETCoreApp,Version=v10.0"]!["Microsoft.TestPlatform.TestHost/1.0.0"]!["dependencies"] =
            new JsonObject { ["Tests"] = "1.0.0" };
        File.WriteAllText(depsPath, deps.ToJsonString());

        Assert.Matches("^[0-9a-f]{64}$", await fixture.Validate());
    }

    [Theory]
    [InlineData("parent-query")]
    [InlineData("metadata-updater")]
    [InlineData("binary-formatter")]
    [InlineData("unknown")]
    [InlineData("properties-array")]
    public async Task ValidateAsync_RejectsInvalidRuntimePropertyValues(string change)
    {
        using var fixture = new Fixture();
        var path = TestPathUtils.PathUnder(fixture.Root, "Tests.runtimeconfig.json");
        var config = JsonNode.Parse(File.ReadAllText(path))!;
        config["runtimeOptions"]!["configProperties"] = change switch
        {
            "parent-query" => new JsonObject { ["MSTest.EnableParentProcessQuery"] = false },
            "metadata-updater" => new JsonObject { ["System.Reflection.Metadata.MetadataUpdater.IsSupported"] = true },
            "binary-formatter" => new JsonObject { ["System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization"] = true },
            "unknown" => new JsonObject { ["APP_PATHS"] = "/scratch" },
            _ => new JsonArray()
        };
        File.WriteAllText(path, config.ToJsonString());

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
        Assert.Contains("runtime propert", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Calls);
    }

    [Fact]
    public async Task ValidateAsync_ResolvesManagedReferencesAndBatchesFrameworkBlocks()
    {
        using var fixture = new Fixture();
        var names = Enumerable.Range(0, 130).Select(i => $"Framework{i:D3}").Append("ZLarge").ToArray();
        var assemblies = names.ToDictionary(name => name, name => AssemblyBytes(name), StringComparer.Ordinal);
        var large = assemblies["ZLarge"];
        Array.Resize(ref large, 3 * 1024 * 1024 + 17);
        assemblies["ZLarge"] = large;
        File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "Tests.dll"),
            AssemblyBytes("Tests", references: names.Select(name => new ManagedReference(name)).ToArray()));
        var image = new FrameworkImage(assemblies);

        Assert.Matches("^[0-9a-f]{64}$", await ValidateWithImage(fixture, image.Shell));

        var blocks = new HashSet<(string Name, int Index)>();
        foreach (var call in image.BlockCalls)
        {
            Assert.InRange((call.Count - 4) / 2, 1, 128);
            long bytes = 0;
            for (var i = 4; i < call.Count; i += 2)
            {
                var name = call[i][..^4];
                var index = int.Parse(call[i + 1], System.Globalization.CultureInfo.InvariantCulture);
                Assert.True(blocks.Add((name, index)));
                bytes += Math.Min(1024 * 1024, assemblies[name].Length - (long)index * 1024 * 1024);
            }

            Assert.InRange(bytes, 1L, 3L * 1024 * 1024);
        }

        Assert.Contains(image.BlockCalls, call => (call.Count - 4) / 2 == 128);
        Assert.Contains(("ZLarge", 3), blocks);
        foreach (var (name, bytes) in assemblies)
        {
            for (var index = 0; index * 1024 * 1024 < bytes.Length; index++)
            {
                Assert.Contains((name, index), blocks);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidateAsync_ResolvesFullPublicKeysAndTokens(bool fullKeyReference)
    {
        using var fixture = new Fixture();
        var publicKey = Convert.FromHexString("00000000000000000400000000000000");
        var token = SHA1.HashData(publicKey)[^8..].Reverse().ToArray();
        var image = new FrameworkImage(new Dictionary<string, byte[]>
        {
            ["Shared"] = AssemblyBytes("Shared", publicKey: publicKey)
        });
        File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "Tests.dll"),
            AssemblyBytes("Tests", references:
            [
                new ManagedReference("Shared", Key: fullKeyReference ? publicKey : token, FullKey: fullKeyReference)
            ]));

        Assert.Matches("^[0-9a-f]{64}$", await ValidateWithImage(fixture, image.Shell));
    }

    [Theory]
    [InlineData("missing", "unresolved managed reference")]
    [InlineData("newer", "unresolved managed reference")]
    [InlineData("token", "incompatible framework reference")]
    [InlineData("bad-token", "public key token")]
    [InlineData("culture", "unresolved managed reference")]
    public async Task ValidateAsync_RejectsUnresolvableManagedReferences(string change, string reason)
    {
        using var fixture = new Fixture();
        var reference = change switch
        {
            "missing" => new ManagedReference("Missing"),
            "newer" => new ManagedReference("Shared", new Version(2, 0, 0, 0)),
            "token" => new ManagedReference("Shared", Key: new byte[8]),
            "bad-token" => new ManagedReference("Shared", Key: new byte[7]),
            _ => new ManagedReference("Shared", Culture: "fr")
        };
        File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "Tests.dll"),
            AssemblyBytes("Tests", references: [reference]));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateAsync_ResolvesLocalizedAndSignedCopyLocalAssemblies()
    {
        using var fixture = new Fixture();
        var publicKey = Convert.FromHexString("00000000000000000400000000000000");
        var token = SHA1.HashData(publicKey)[^8..].Reverse().ToArray();
        Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, "fr"));
        File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "fr", "Tests.resources.dll"),
            AssemblyBytes("Tests.resources", culture: "fr"));
        File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "CopyLocal.dll"),
            AssemblyBytes("CopyLocal", publicKey: publicKey));
        File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "Tests.dll"), AssemblyBytes("Tests", references:
        [
            new ManagedReference("CopyLocal", new Version(0, 9, 0, 0), Key: token),
            new ManagedReference("Tests.resources", Culture: "fr")
        ]));
        var path = TestPathUtils.PathUnder(fixture.Root, "Tests.deps.json");
        var deps = JsonNode.Parse(File.ReadAllText(path))!;
        var entries = deps["targets"]![".NETCoreApp,Version=v10.0"]!;
        var project = entries["Tests/1.0.0"]!;
        project["dependencies"]!["CopyLocal"] = "1.0.0";
        project["resources"] = new JsonObject
        {
            ["lib/net10.0/fr/Tests.resources.dll"] = new JsonObject { ["locale"] = "fr" }
        };
        entries["CopyLocal/1.0.0"] = new JsonObject
        {
            ["runtime"] = new JsonObject
            {
                ["CopyLocal.dll"] = new JsonObject { ["assemblyVersion"] = "1.0.0.0", ["fileVersion"] = "1.0.0.0" }
            }
        };
        deps["libraries"]!["CopyLocal/1.0.0"] = new JsonObject
        {
            ["type"] = "reference",
            ["serviceable"] = false,
            ["sha512"] = ""
        };
        File.WriteAllText(path, deps.ToJsonString());

        Assert.Matches("^[0-9a-f]{64}$", await fixture.Validate());
    }

    [Theory]
    [InlineData("missing-library", "library entries")]
    [InlineData("libraries-array", "libraries")]
    [InlineData("entries-array", "target entries")]
    [InlineData("invalid-key", "library name")]
    [InlineData("invalid-type", "library type")]
    [InlineData("serviceable", "library metadata")]
    [InlineData("project-hash", "project path")]
    [InlineData("project-path", "project path")]
    [InlineData("dependency-name", "dependency")]
    [InlineData("dependency-type", "dependency")]
    [InlineData("dependency-version", "dependency")]
    [InlineData("assets-array", "assets")]
    [InlineData("asset-path", "asset path")]
    [InlineData("runtime-extension", "runtime asset")]
    [InlineData("asset-type", "asset version")]
    [InlineData("asset-revision", "asset version")]
    [InlineData("native-version", "asset version")]
    [InlineData("resource-locale", "resource asset")]
    [InlineData("host-origin", "test host origin")]
    [InlineData("project-origin", "test assembly origin")]
    [InlineData("compilation-options", "compilation options")]
    public async Task ValidateAsync_RejectsMalformedManifestAtItsBoundary(string change, string reason)
    {
        using var fixture = new Fixture();
        var path = TestPathUtils.PathUnder(fixture.Root, "Tests.deps.json");
        var deps = JsonNode.Parse(File.ReadAllText(path))!;
        var targets = deps["targets"]!;
        var entries = targets[".NETCoreApp,Version=v10.0"]!;
        var project = entries["Tests/1.0.0"]!;
        var libraries = deps["libraries"]!;
        var metadata = libraries["Tests/1.0.0"]!;
        var host = libraries["Microsoft.TestPlatform.TestHost/1.0.0"]!;
        switch (change)
        {
            case "missing-library":
                libraries.AsObject().Remove("Tests/1.0.0");
                break;
            case "libraries-array":
                deps["libraries"] = new JsonArray();
                break;
            case "entries-array":
                targets[".NETCoreApp,Version=v10.0"] = new JsonArray();
                break;
            case "invalid-key":
                entries["Invalid"] = new JsonObject();
                libraries["Invalid"] = new JsonObject();
                break;
            case "invalid-type":
                metadata["type"] = "unknown";
                break;
            case "serviceable":
                metadata["serviceable"] = "false";
                break;
            case "project-hash":
                metadata["sha512"] = "unexpected";
                break;
            case "project-path":
                metadata["path"] = "unexpected";
                break;
            case "dependency-name":
                project["dependencies"] = new JsonObject { ["../host"] = "1.0.0" };
                break;
            case "dependency-type":
                project["dependencies"] = new JsonObject { ["Microsoft.TestPlatform.TestHost"] = 1 };
                break;
            case "dependency-version":
                project["dependencies"] = new JsonObject { ["Microsoft.TestPlatform.TestHost"] = "../1" };
                break;
            case "assets-array":
                project["runtime"] = new JsonArray();
                break;
            case "asset-path":
                project["runtime"] = new JsonObject { ["lib/../Tests.dll"] = new JsonObject() };
                break;
            case "runtime-extension":
                project["runtime"] = new JsonObject { ["Tests.exe"] = new JsonObject() };
                break;
            case "asset-type":
                project["runtime"]!["Tests.dll"] = new JsonObject { ["fileVersion"] = 1 };
                break;
            case "asset-revision":
                project["runtime"]!["Tests.dll"] = new JsonObject { ["fileVersion"] = "1.0" };
                break;
            case "native-version":
                project["native"] = new JsonObject
                {
                    ["libfixture.so"] = new JsonObject { ["assemblyVersion"] = "1.0.0.0" }
                };
                break;
            case "resource-locale":
                project["resources"] = new JsonObject
                {
                    ["lib/fr/Tests.resources.dll"] = new JsonObject { ["locale"] = "de" }
                };
                break;
            case "host-origin":
                host["type"] = "reference";
                host.AsObject().Remove("path");
                host.AsObject().Remove("hashPath");
                host["sha512"] = "";
                break;
            case "project-origin":
                metadata["type"] = "reference";
                break;
            case "compilation-options":
                deps["compilationOptions"] = new JsonObject { ["unsafe"] = true };
                break;
        }

        File.WriteAllText(path, deps.ToJsonString());
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Calls);
    }

    [Theory]
    [InlineData("header", "framework header")]
    [InlineData("hash", "framework version")]
    [InlineData("target", "framework target")]
    [InlineData("empty", "empty framework")]
    [InlineData("asset-version", "framework assembly")]
    [InlineData("hash-line", "framework hash")]
    [InlineData("hash-size", "framework hash")]
    [InlineData("hash-duplicate", "framework size")]
    [InlineData("block-count", "framework blocks")]
    [InlineData("block-identity", "framework block identity")]
    [InlineData("block-size", "framework block size")]
    public async Task ValidateAsync_RejectsMalformedFrameworkResponses(string change, string reason)
    {
        using var fixture = new Fixture();
        async Task<string> Shell(IReadOnlyList<string> args, CancellationToken cancellationToken)
        {
            var response = await fixture.Shell(args, cancellationToken);
            if (args[1].Contains("sort -V", StringComparison.Ordinal))
            {
                if (change == "header")
                {
                    return "10.0.16";
                }

                if (change == "hash")
                {
                    return response.Replace(new string('a', 64), "invalid", StringComparison.Ordinal);
                }

                if (change is "target" or "empty" or "asset-version")
                {
                    var lines = response.Split('\n', 3);
                    var deps = JsonNode.Parse(lines[2])!;
                    if (change == "target")
                    {
                        deps["runtimeTarget"]!["name"] = ".NETCoreApp,Version=v10.0/linux-x64";
                    }
                    else
                    {
                        var runtime = deps["targets"]![".NETCoreApp,Version=v10.0/linux-arm64"]!["runtime/10.0.16"]!["runtime"]!;
                        if (change == "empty")
                        {
                            runtime.AsObject().Clear();
                        }
                        else
                        {
                            runtime["Shared.dll"]!["assemblyVersion"] = "invalid";
                        }
                    }

                    return lines[0] + "\n" + lines[1] + "\n" + deps.ToJsonString();
                }
            }
            else if (args[1].Contains("stat -c", StringComparison.Ordinal))
            {
                var parts = response.TrimEnd('\n').Split(' ');
                return change switch
                {
                    "hash-line" => "invalid",
                    "hash-size" => $"{parts[0]} 0 {parts[2]}\n",
                    "hash-duplicate" => response + response,
                    _ => response
                };
            }
            else
            {
                return change switch
                {
                    "block-count" => "",
                    "block-identity" => response.Replace("Shared.dll 0 ", "Shared.dll 1 ", StringComparison.Ordinal),
                    "block-size" => "Shared.dll 0 \n",
                    _ => response
                };
            }

            return response;
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ValidateWithImage(fixture, Shell));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateAsync_RejectsLocalAssemblyThatCollidesWithFramework()
    {
        using var fixture = new Fixture();
        File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "Shared.dll"), AssemblyBytes("Shared"));
        var path = TestPathUtils.PathUnder(fixture.Root, "Tests.deps.json");
        var deps = JsonNode.Parse(File.ReadAllText(path))!;
        var entries = deps["targets"]![".NETCoreApp,Version=v10.0"]!;
        entries["Tests/1.0.0"]!["dependencies"]!["Shared"] = "1.0.0";
        entries["Shared/1.0.0"] = new JsonObject
        {
            ["runtime"] = new JsonObject { ["Shared.dll"] = new JsonObject() }
        };
        deps["libraries"]!["Shared/1.0.0"] = new JsonObject
        {
            ["type"] = "project",
            ["serviceable"] = false,
            ["sha512"] = ""
        };
        File.WriteAllText(path, deps.ToJsonString());

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
        Assert.Contains("framework assembly collision", error.Message, StringComparison.Ordinal);
        Assert.Single(fixture.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidateAsync_RejectsIncompatibleCopyLocalReferences(bool wrongToken)
    {
        using var fixture = new Fixture();
        File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "CopyLocal.dll"), AssemblyBytes("CopyLocal"));
        File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "Tests.dll"), AssemblyBytes("Tests", references:
        [
            new ManagedReference("CopyLocal", wrongToken ? new Version(1, 0, 0, 0) : new Version(2, 0, 0, 0),
                Key: wrongToken ? new byte[8] : null)
        ]));
        var path = TestPathUtils.PathUnder(fixture.Root, "Tests.deps.json");
        var deps = JsonNode.Parse(File.ReadAllText(path))!;
        var entries = deps["targets"]![".NETCoreApp,Version=v10.0"]!;
        entries["Tests/1.0.0"]!["dependencies"]!["CopyLocal"] = "1.0.0";
        entries["CopyLocal/1.0.0"] = new JsonObject
        {
            ["runtime"] = new JsonObject { ["CopyLocal.dll"] = new JsonObject() }
        };
        deps["libraries"]!["CopyLocal/1.0.0"] = new JsonObject
        {
            ["type"] = "reference",
            ["serviceable"] = false,
            ["sha512"] = ""
        };
        File.WriteAllText(path, deps.ToJsonString());

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
        Assert.Contains("ambiguous or incompatible managed reference", error.Message, StringComparison.Ordinal);
        Assert.Single(fixture.Calls);
    }

    [Fact]
    public async Task ValidateAsync_RejectsFrameworkImageWithWrongManagedIdentity()
    {
        using var fixture = new Fixture();
        var image = new FrameworkImage(new Dictionary<string, byte[]> { ["Shared"] = AssemblyBytes("Different") });

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ValidateWithImage(fixture, image.Shell));
        Assert.Contains("framework assembly identity", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("framework", "framework")]
    [InlineData("relative-root", "root")]
    [InlineData("relative-assembly", "root")]
    [InlineData("extension", "assembly path")]
    [InlineData("missing-root", "output root")]
    [InlineData("missing-adapter", "required files")]
    [InlineData("invalid-name", "output name")]
    [InlineData("extra-deps", "extra loader configuration")]
    [InlineData("dll-config", "extra loader configuration")]
    public async Task ValidateAsync_RejectsInvalidOutputPathsAndLoaderFiles(string change, string reason)
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var assembly = TestPathUtils.PathUnder(root, "Tests.dll");
        var framework = "net10.0";
        switch (change)
        {
            case "framework":
                framework = "net10.0-windows";
                break;
            case "relative-root":
                root = "relative";
                break;
            case "relative-assembly":
                assembly = "Tests.dll";
                break;
            case "extension":
                assembly = TestPathUtils.PathUnder(root, "Tests.exe");
                break;
            case "missing-root":
                root = TestPathUtils.PathUnder(root, "missing");
                assembly = TestPathUtils.PathUnder(root, "Tests.dll");
                break;
            case "missing-adapter":
                File.Delete(TestPathUtils.PathUnder(root, "xunit.runner.visualstudio.testadapter.dll"));
                break;
            case "invalid-name":
                File.WriteAllText(TestPathUtils.PathUnder(root, "unsafe name"), "");
                break;
            case "extra-deps":
                File.WriteAllText(TestPathUtils.PathUnder(root, "Other.deps.json"), "{}");
                break;
            case "dll-config":
                File.WriteAllText(TestPathUtils.PathUnder(root, "Tests.dll.config"), "{}");
                break;
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ProtectedTestRuntime.ValidateAsync(root, assembly, framework, fixture.Shell, CancellationToken.None));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Calls);
    }

    [Fact]
    public async Task ValidateAsync_RejectsDuplicatePropertiesInsideArrays()
    {
        using var fixture = new Fixture();
        File.WriteAllText(TestPathUtils.PathUnder(fixture.Root, "Tests.runtimeconfig.json"),
            """{"runtimeOptions":{"configProperties":[{"key":1,"key":2}]}}""");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
        Assert.Contains("duplicate json property", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Calls);
    }

    [Theory]
    [InlineData(CorFlags.Requires32Bit)]
    [InlineData(CorFlags.Prefers32Bit)]
    [InlineData(CorFlags.NativeEntryPoint)]
    public async Task ValidateAsync_RejectsManagedImagesWithUnsupportedFlags(CorFlags flag)
    {
        using var fixture = new Fixture();
        File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "Tests.dll"),
            AssemblyBytes("Tests", flags: CorFlags.ILOnly | flag));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
        Assert.Contains("managed image format", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Calls);
    }

    [Fact]
    public async Task ValidateAsync_RejectsAdapterDeclaredAsAnOrdinaryDependency()
    {
        using var fixture = new Fixture();
        var path = TestPathUtils.PathUnder(fixture.Root, "Tests.deps.json");
        var deps = JsonNode.Parse(File.ReadAllText(path))!;
        deps["targets"]![".NETCoreApp,Version=v10.0"]!["Tests/1.0.0"]!["runtime"]![
            "xunit.runner.visualstudio.testadapter.dll"] = new JsonObject();
        File.WriteAllText(path, deps.ToJsonString());

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
        Assert.Contains("adapter collision", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Calls);
    }

    [Theory]
    [InlineData("hash-length")]
    [InlineData("hash-prefix")]
    [InlineData("hash-path")]
    public async Task ValidateAsync_RejectsInvalidPackageProvenance(string change)
    {
        using var fixture = new Fixture();
        var path = TestPathUtils.PathUnder(fixture.Root, "Tests.deps.json");
        var deps = JsonNode.Parse(File.ReadAllText(path))!;
        var package = deps["libraries"]!["Microsoft.TestPlatform.TestHost/1.0.0"]!;
        switch (change)
        {
            case "hash-length":
                package["sha512"] = "sha512-" + Convert.ToBase64String(new byte[32]);
                break;
            case "hash-prefix":
                package["sha512"] = Convert.ToBase64String(new byte[64]);
                break;
            case "hash-path":
                package["hashPath"] = "../host.nupkg.sha512";
                break;
        }

        File.WriteAllText(path, deps.ToJsonString());
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
        Assert.Contains("package path or hash", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Calls);
    }

    [Fact]
    public async Task ValidateAsync_BindsFilesAndFrameworkWithoutBindingHostPaths()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        var digest = await first.Validate();
        Assert.Matches("^[0-9a-f]{64}$", digest);
        Assert.Equal(digest, await first.Validate());
        Assert.Equal(digest, await second.Validate());
        Assert.Contains(first.Calls, args => args[1].Contains("dd if=", StringComparison.Ordinal));

        File.WriteAllText(TestPathUtils.PathUnder(first.Root, "Tests.pdb"), "changed");
        Assert.NotEqual(digest, await first.Validate());
    }

    [Fact]
    public async Task ValidateAsync_BindsCopyLocalManagedReferenceFromSdkDependencyManifest()
    {
        using var fixture = new Fixture();
        var path = TestPathUtils.PathUnder(fixture.Root, "Tests.deps.json");
        var deps = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var entries = deps["targets"]![".NETCoreApp,Version=v10.0"]!.AsObject();
        entries["Tests/1.0.0"]!["dependencies"]!["CopyLocal"] = "1.0.0.0";
        entries["CopyLocal/1.0.0.0"] = new JsonObject
        {
            ["runtime"] = new JsonObject { ["CopyLocal.dll"] = new JsonObject { ["assemblyVersion"] = "1.0.0.0" } }
        };
        deps["libraries"]!["CopyLocal/1.0.0.0"] = new JsonObject
        {
            ["type"] = "reference",
            ["serviceable"] = false,
            ["sha512"] = ""
        };
        File.WriteAllText(path, deps.ToJsonString());
        File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "CopyLocal.dll"), AssemblyBytes("CopyLocal"));
        File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "Tests.dll"),
            AssemblyBytes("Tests", new Version(1, 0, 0, 0), referenceName: "CopyLocal"));

        Assert.Matches("^[0-9a-f]{64}$", await fixture.Validate());

        File.Delete(TestPathUtils.PathUnder(fixture.Root, "CopyLocal.dll"));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
    }

    [Theory]
    [InlineData("probing")]
    [InlineData("startup")]
    [InlineData("unsafe-property")]
    [InlineData("wrong-framework")]
    [InlineData("duplicate")]
    [InlineData("malformed")]
    [InlineData("missing-config")]
    public async Task ValidateAsync_RejectsUnsafeRuntimeConfiguration(string change)
    {
        using var fixture = new Fixture();
        var path = TestPathUtils.PathUnder(fixture.Root, "Tests.runtimeconfig.json");
        var json = File.ReadAllText(path);
        switch (change)
        {
            case "probing":
                json = json.Replace("\"tfm\":", "\"additionalProbingPaths\":[\"/scratch\"],\"tfm\":", StringComparison.Ordinal);
                break;
            case "startup":
                json = json.Replace("\"tfm\":", "\"startupHooks\":[\"evil.dll\"],\"tfm\":", StringComparison.Ordinal);
                break;
            case "unsafe-property":
                json = json.Replace("\"tfm\":", "\"configProperties\":{\"APP_PATHS\":\"/scratch\"},\"tfm\":", StringComparison.Ordinal);
                break;
            case "wrong-framework":
                json = json.Replace("10.0.0", "9.0.0", StringComparison.Ordinal);
                break;
            case "duplicate":
                json = json.Replace("\"tfm\":", "\"tfm\":\"net10.0\",\"tfm\":", StringComparison.Ordinal);
                break;
            case "malformed":
                json = "{";
                break;
            case "missing-config":
                File.Delete(path);
                break;
        }

        if (change != "missing-config")
        {
            File.WriteAllText(path, json);
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
        Assert.True(error.Message.Length < 150);
        Assert.Empty(fixture.Calls);
    }

    [Theory]
    [InlineData("rid")]
    [InlineData("traversal")]
    [InlineData("missing")]
    [InlineData("duplicate-asset")]
    [InlineData("wrong-host")]
    [InlineData("unknown-dependency")]
    [InlineData("runtime-targets")]
    [InlineData("extra-adapter")]
    [InlineData("extra-dll")]
    [InlineData("extra-config")]
    [InlineData("wrong-identity")]
    [InlineData("framework-collision")]
    [InlineData("wrong-reference-version")]
    [InlineData("wrong-reference-token")]
    [InlineData("asset-version")]
    [InlineData("asset-version-format")]
    [InlineData("package-path")]
    [InlineData("package-hash")]
    [InlineData("resource-culture")]
    [InlineData("orphan-library")]
    [InlineData("duplicate-library")]
    [InlineData("non-il-image")]
    [InlineData("invalid-native-image")]
    public async Task ValidateAsync_RejectsInvalidDependencyGraphs(string change)
    {
        using var fixture = new Fixture();
        var path = TestPathUtils.PathUnder(fixture.Root, "Tests.deps.json");
        var deps = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var entries = deps["targets"]![".NETCoreApp,Version=v10.0"]!.AsObject();
        var project = entries["Tests/1.0.0"]!.AsObject();
        switch (change)
        {
            case "rid":
                deps["runtimeTarget"]!["name"] = ".NETCoreApp,Version=v10.0/linux-arm64";
                break;
            case "traversal":
                project["runtime"] = new JsonObject { ["../Tests.dll"] = new JsonObject() };
                break;
            case "missing":
                File.Delete(TestPathUtils.PathUnder(fixture.Root, "testhost.dll"));
                break;
            case "duplicate-asset":
                project["runtime"]!["lib/net10.0/Tests.dll"] = new JsonObject();
                break;
            case "wrong-host":
                entries["Other/1.0.0"] = entries["Microsoft.TestPlatform.TestHost/1.0.0"]!.DeepClone();
                entries.Remove("Microsoft.TestPlatform.TestHost/1.0.0");
                deps["libraries"]!["Other/1.0.0"] = deps["libraries"]!["Microsoft.TestPlatform.TestHost/1.0.0"]!.DeepClone();
                deps["libraries"]!.AsObject().Remove("Microsoft.TestPlatform.TestHost/1.0.0");
                break;
            case "unknown-dependency":
                project["dependencies"] = new JsonObject { ["Missing"] = "1.0.0" };
                break;
            case "runtime-targets":
                project["runtimeTargets"] = new JsonObject();
                break;
            case "extra-adapter":
                File.WriteAllText(TestPathUtils.PathUnder(fixture.Root, "other.testadapter.dll"), "");
                break;
            case "extra-dll":
                File.WriteAllText(TestPathUtils.PathUnder(fixture.Root, "extra.dll"), "");
                break;
            case "extra-config":
                File.WriteAllText(TestPathUtils.PathUnder(fixture.Root, "Tests.runtimeconfig.dev.json"), "{}");
                break;
            case "wrong-identity":
                File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "Tests.dll"), AssemblyBytes("Different"));
                break;
            case "framework-collision":
                File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "Shared.dll"), AssemblyBytes("Shared"));
                entries["Shared/1.0.0"] = new JsonObject { ["runtime"] = new JsonObject { ["Shared.dll"] = new JsonObject() } };
                deps["libraries"]!["Shared/1.0.0"] = new JsonObject
                {
                    ["type"] = "project",
                    ["serviceable"] = false,
                    ["sha512"] = ""
                };
                break;
            case "wrong-reference-version":
            case "wrong-reference-token":
                File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "Tests.dll"), AssemblyBytes("Tests",
                    change == "wrong-reference-version" ? new Version(2, 0, 0, 0) : new Version(1, 0, 0, 0),
                    change == "wrong-reference-token" ? new byte[8] : null));
                break;
            case "asset-version":
            case "asset-version-format":
                project["runtime"]!["Tests.dll"] = new JsonObject
                {
                    ["assemblyVersion"] = change == "asset-version" ? "2.0.0.0" : "invalid"
                };
                break;
            case "package-path":
                deps["libraries"]!["Microsoft.TestPlatform.TestHost/1.0.0"]!["path"] = "other/1.0.0";
                break;
            case "package-hash":
                deps["libraries"]!["Microsoft.TestPlatform.TestHost/1.0.0"]!["sha512"] = "sha512-invalid";
                break;
            case "resource-culture":
                Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, "fr"));
                File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "fr", "Tests.resources.dll"),
                    AssemblyBytes("Tests.resources"));
                project["resources"] = new JsonObject
                {
                    ["lib/net10.0/fr/Tests.resources.dll"] = new JsonObject { ["locale"] = "fr" }
                };
                break;
            case "orphan-library":
            case "duplicate-library":
                var library = change == "orphan-library" ? "Other/1.0.0" : "tests/2.0.0";
                entries[library] = new JsonObject();
                deps["libraries"]![library] = new JsonObject
                {
                    ["type"] = "project",
                    ["serviceable"] = false,
                    ["sha512"] = ""
                };
                break;
            case "non-il-image":
                File.WriteAllBytes(TestPathUtils.PathUnder(fixture.Root, "Tests.dll"),
                    AssemblyBytes("Tests", flags: 0));
                break;
            case "invalid-native-image":
                File.WriteAllText(TestPathUtils.PathUnder(fixture.Root, "libfixture.so"), "not an ELF image");
                project["native"] = new JsonObject { ["libfixture.so"] = new JsonObject() };
                break;
        }

        File.WriteAllText(path, deps.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("block")]
    [InlineData("version")]
    [InlineData("target")]
    [InlineData("truncated")]
    public async Task ValidateAsync_RejectsInconsistentPinnedFrameworkResponses(string change)
    {
        using var fixture = new Fixture { Corrupt = change };
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
    }

    [Fact]
    public async Task ValidateAsync_RejectsOutsidePathsAndCancellation()
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<InvalidDataException>(() => ProtectedTestRuntime.ValidateAsync(
            fixture.Root, TestPathUtils.PathUnder(fixture.Root, "other", "Tests.dll"), "net10.0", fixture.Shell, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => ProtectedTestRuntime.ValidateAsync(
            fixture.Root, TestPathUtils.PathUnder(fixture.Root, "Tests.dll"), "net10.0/../../scratch", fixture.Shell, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProtectedTestRuntime.ValidateAsync(
            fixture.Root, TestPathUtils.PathUnder(fixture.Root, "Tests.dll"), "net10.0", fixture.Shell, cancelled.Token));
        Assert.Empty(fixture.Calls);
    }

    [Fact]
    public async Task ValidateAsync_RejectsLinksAndOversizedJson()
    {
        using var fixture = new Fixture();
        if (!OperatingSystem.IsWindows())
        {
            var link = TestPathUtils.PathUnder(fixture.Root, "link");
            File.CreateSymbolicLink(link, TestPathUtils.PathUnder(fixture.Root, "Tests.dll"));
            await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
            File.Delete(link);
        }

        File.WriteAllText(TestPathUtils.PathUnder(fixture.Root, "Tests.runtimeconfig.json"), new string(' ', 4 * 1024 * 1024 + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Validate());
    }

    internal sealed class Fixture : IDisposable
    {
        private readonly byte[] _shared = AssemblyBytes("Shared");

        public Fixture()
        {
            Root = Directory.CreateTempSubdirectory("protected-runtime-").FullName;
            File.WriteAllBytes(TestPathUtils.PathUnder(Root, "Tests.dll"), AssemblyBytes("Tests", new Version(1, 0, 0, 0)));
            File.WriteAllBytes(TestPathUtils.PathUnder(Root, "testhost.dll"), AssemblyBytes("testhost"));
            File.WriteAllBytes(TestPathUtils.PathUnder(Root, "xunit.runner.visualstudio.testadapter.dll"),
                AssemblyBytes("xunit.runner.visualstudio.testadapter"));
            File.WriteAllText(TestPathUtils.PathUnder(Root, "Tests.runtimeconfig.json"),
                """{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}""");
            File.WriteAllText(TestPathUtils.PathUnder(Root, "Tests.deps.json"),
                """
                {
                  "runtimeTarget":{"name":".NETCoreApp,Version=v10.0","signature":""},
                  "compilationOptions":{},
                  "targets":{".NETCoreApp,Version=v10.0":{
                    "Tests/1.0.0":{"dependencies":{"Microsoft.TestPlatform.TestHost":"1.0.0"},"runtime":{"Tests.dll":{}}},
                    "Microsoft.TestPlatform.TestHost/1.0.0":{"runtime":{"lib/net8.0/testhost.dll":{}}}
                  }},
                  "libraries":{
                    "Tests/1.0.0":{"type":"project","serviceable":false,"sha512":""},
                    "Microsoft.TestPlatform.TestHost/1.0.0":{
                      "type":"package","serviceable":true,"sha512":"HASH",
                      "path":"microsoft.testplatform.testhost/1.0.0","hashPath":"microsoft.testplatform.testhost.1.0.0.nupkg.sha512"
                    }
                  }
                }
                """.Replace("HASH", "sha512-" + Convert.ToBase64String(new byte[64]), StringComparison.Ordinal));
        }

        public string Root { get; }
        public string? Corrupt { get; init; }
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<string> Validate() => ProtectedTestRuntime.ValidateAsync(
            Root, TestPathUtils.PathUnder(Root, "Tests.dll"), "net10.0", Shell, CancellationToken.None);

        public Task<string> Shell(IReadOnlyList<string> args, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(args.ToArray());
            Assert.Equal("-c", args[0]);
            Assert.Equal("sh", args[2]);
            if (args[1].Contains("sort -V", StringComparison.Ordinal))
            {
                Assert.Equal("10.0", args[3]);
                var version = Corrupt == "version" ? "9.0.16" : "10.0.16";
                var target = Corrupt == "target" ? "osx-arm64" : "linux-arm64";
                return Task.FromResult(version + "\n" + new string('a', 64) + "\n" +
                    """{"runtimeTarget":{"name":".NETCoreApp,Version=v10.0/PLATFORM"},"targets":{".NETCoreApp,Version=v10.0/PLATFORM":{"runtime/10.0.16":{"runtime":{"Shared.dll":{"assemblyVersion":"1.0.0.0"}}}}}}""".Replace("PLATFORM", target, StringComparison.Ordinal));
            }

            if (args[1].Contains("stat -c", StringComparison.Ordinal))
            {
                Assert.Equal("Shared.dll", args[4]);
                var hash = Corrupt == "hash" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(_shared)).ToLowerInvariant();
                return Task.FromResult($"{hash} {_shared.Length} Shared.dll\n");
            }

            Assert.Contains("dd if=", args[1], StringComparison.Ordinal);
            Assert.Equal("Shared.dll", args[4]);
            var bytes = Corrupt == "block" ? new byte[_shared.Length] : _shared;
            var data = Corrupt == "truncated" ? "" : Convert.ToBase64String(bytes);
            return Task.FromResult($"Shared.dll 0 {data}\n");
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private static Task<string> ValidateWithImage(
        Fixture fixture, Func<IReadOnlyList<string>, CancellationToken, Task<string>> shell) =>
        ProtectedTestRuntime.ValidateAsync(fixture.Root, TestPathUtils.PathUnder(fixture.Root, "Tests.dll"),
            "net10.0", shell, CancellationToken.None);

    private sealed record ManagedReference(
        string Name, Version? Version = null, string Culture = "", byte[]? Key = null, bool FullKey = false);

    private sealed class FrameworkImage(Dictionary<string, byte[]> assemblies)
    {
        public List<IReadOnlyList<string>> BlockCalls { get; } = [];

        public Task<string> Shell(IReadOnlyList<string> args, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("-c", args[0]);
            Assert.Equal("sh", args[2]);
            if (args[1].Contains("sort -V", StringComparison.Ordinal))
            {
                Assert.Equal("10.0", args[3]);
                var runtime = new JsonObject();
                foreach (var name in assemblies.Keys)
                {
                    runtime[name + ".dll"] = new JsonObject { ["assemblyVersion"] = "1.0.0.0" };
                }

                var deps = new JsonObject
                {
                    ["runtimeTarget"] = new JsonObject { ["name"] = ".NETCoreApp,Version=v10.0/linux-arm64" },
                    ["targets"] = new JsonObject
                    {
                        [".NETCoreApp,Version=v10.0/linux-arm64"] = new JsonObject
                        {
                            ["runtime/10.0.16"] = new JsonObject { ["runtime"] = runtime }
                        }
                    }
                };
                return Task.FromResult("10.0.16\n" + new string('a', 64) + "\n" + deps.ToJsonString());
            }

            Assert.Equal("10.0.16", args[3]);
            if (args[1].Contains("stat -c", StringComparison.Ordinal))
            {
                var lines = args.Skip(4).Select(name =>
                {
                    var bytes = assemblies[name[..^4]];
                    var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    return $"{hash} {bytes.Length} {name}\n";
                });
                return Task.FromResult(string.Concat(lines));
            }

            Assert.Contains("dd if=", args[1], StringComparison.Ordinal);
            BlockCalls.Add(args.ToArray());
            var blocks = new List<string>();
            for (var i = 4; i < args.Count; i += 2)
            {
                var name = args[i];
                var index = int.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture);
                var bytes = assemblies[name[..^4]];
                var start = index * 1024 * 1024;
                var length = Math.Min(1024 * 1024, bytes.Length - start);
                blocks.Add($"{name} {index} {Convert.ToBase64String(bytes, start, length)}\n");
            }

            return Task.FromResult(string.Concat(blocks));
        }
    }

    private static byte[] AssemblyBytes(
        string name, Version? reference = null, byte[]? token = null, CorFlags flags = CorFlags.ILOnly,
        string referenceName = "Shared", IReadOnlyList<ManagedReference>? references = null,
        byte[]? publicKey = null, string culture = "")
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"), metadata.GetOrAddGuid(Guid.Empty), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(name), new Version(1, 0, 0, 0),
            culture.Length == 0 ? default : metadata.GetOrAddString(culture),
            publicKey is null ? default : metadata.GetOrAddBlob(publicKey),
            publicKey is null ? (AssemblyFlags)0 : AssemblyFlags.PublicKey, (AssemblyHashAlgorithm)0);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        if (reference is not null)
        {
            metadata.AddAssemblyReference(metadata.GetOrAddString(referenceName), reference, default,
                token is null ? default : metadata.GetOrAddBlob(token), (AssemblyFlags)0, default);
        }

        foreach (var item in references ?? [])
        {
            metadata.AddAssemblyReference(metadata.GetOrAddString(item.Name), item.Version ?? new Version(1, 0, 0, 0),
                item.Culture.Length == 0 ? default : metadata.GetOrAddString(item.Culture),
                item.Key is null ? default : metadata.GetOrAddBlob(item.Key),
                item.FullKey ? AssemblyFlags.PublicKey : (AssemblyFlags)0, default);
        }

        var pe = new ManagedPEBuilder(
            new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder(), flags: flags);
        var output = new BlobBuilder();
        pe.Serialize(output);
        return output.ToArray();
    }
}
