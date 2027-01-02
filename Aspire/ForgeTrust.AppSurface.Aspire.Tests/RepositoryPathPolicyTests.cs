using System.Reflection.Metadata;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CliFx.Infrastructure;
using CliWrap.Buffered;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection(AspireTestCollectionOrderer.RepositoryPathPolicyCollectionName)]
[Trait("TestHost", "path-policy")]
public sealed class RepositoryPathPolicyTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Operation_CompilesDocsFixtureWithTheSourceFromEachSnapshot()
    {
        const string project = "tests/fixtures/docs-concept-consumer/DocsConceptConsumer.csproj";
        const string source = "tests/fixtures/docs-concept-consumer/Paths.cs";
        const string docsSource = "Web/ForgeTrust.AppSurface.Docs/Marker.cs";
        const string overlay = "tests/fixtures/DocsPathPolicyReferences.targets";
        const string originalSource = """
            using System.IO;
            using Fixture.Docs;

            public static class DocsFixturePaths
            {
                public static string Existing(string root) => Path.Combine(root, Marker.Existing);
            }
            """;
        var overlayContent = await File.ReadAllTextAsync(TestPathUtils.PathUnder(
            TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), "tests", "fixtures", "DocsPathPolicyReferences.targets"));
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [project] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <TargetFramework>net10.0</TargetFramework>
                      </PropertyGroup>
                      <ItemGroup>
                        <PackageReference Include="ForgeTrust.AppSurface.Docs" Version="[$(AppSurfacePackageVersion)]" />
                      </ItemGroup>
                    </Project>
                    """,
                [source] = originalSource,
                ["Web/ForgeTrust.AppSurface.Docs/ForgeTrust.AppSurface.Docs.csproj"] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                    </Project>
                    """,
                [docsSource] = """namespace Fixture.Docs; public static class Marker { public const string Existing = "old"; }""",
            });

        await repository.CreateBranchAsync("docs-reference", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [overlay] = overlayContent,
            [docsSource] = """
                namespace Fixture.Docs;
                public static class Marker { public const string Existing = "old"; public const string Added = "new"; }
                """,
            [source] = originalSource.Replace("    public static string Existing", """
                    public static string Added(string root) => Path.Combine(root, Marker.Added);
                    public static string Existing
                """, StringComparison.Ordinal),
        });

        var violation = await repository.RunLocalAsync("main");

        AssertExitCode(violation, 1);
        Assert.Contains(source + ":6:", violation.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(source + ":7:", violation.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_RescansOrdinaryAndOverlayConsumersAfterAnEditToTheDocsProject()
    {
        const string docsProject = "Web/ForgeTrust.AppSurface.Docs/ForgeTrust.AppSurface.Docs.csproj";
        const string ordinarySource = "client/ReferencedCaller.cs";
        const string directSource = "tests/fixtures/docs-native-consumer/Direct/Caller.cs";
        const string transitiveSource = "tests/fixtures/docs-native-consumer/Transitive/Caller.cs";
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <DefineConstants>INCLUDE_SHADOW</DefineConstants>
              </PropertyGroup>
            </Project>
            """;
        const string packageConsumer = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="ForgeTrust.AppSurface.Docs" Version="[$(AppSurfacePackageVersion)]" />
              </ItemGroup>
            </Project>
            """;
        const string caller = """
            using System.IO;
            namespace ReferencedBinding;
            internal static class Caller
            {
                internal static string Read(string root, string child) => Path.Combine(root, child);
            }
            """;
        var overlayContent = await File.ReadAllTextAsync(TestPathUtils.PathUnder(
            TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), "tests", "fixtures", "DocsPathPolicyReferences.targets"));
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(new Dictionary<string, string>
        {
            ["tests/fixtures/DocsPathPolicyReferences.targets"] = overlayContent,
            ["tests/fixtures/docs-native-consumer/Bridge/DocsNativeBridge.csproj"] = packageConsumer,
            ["tests/fixtures/docs-native-consumer/Direct/DocsNativeDirect.csproj"] = packageConsumer,
            ["tests/fixtures/docs-native-consumer/Transitive/DocsNativeTransitive.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Bridge/DocsNativeBridge.csproj" /></ItemGroup>
                </Project>
                """,
            // Keep the plain reference outside both the changed subtree and the Docs overlay.
            // Only the project graph can bring its unchanged caller into this comparison.
            ["client/Client.csproj"] = $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../{docsProject}" /></ItemGroup>
                </Project>
                """,
            [docsProject] = project,
            ["Web/ForgeTrust.AppSurface.Docs/ConditionalDeclaration.cs"] = """
                namespace ReferencedBinding;
                public sealed class Anchor { }
                #if INCLUDE_SHADOW
                public static class Path
                {
                    public static string Combine(string root, string child) => child;
                }
                #endif
                """,
            [ordinarySource] = caller,
            [directSource] = caller,
            [transitiveSource] = caller,
        });
        await repository.CreateBranchAsync("remove-docs-path-binding", new Dictionary<string, string>
        {
            [docsProject] = project.Replace("<DefineConstants>INCLUDE_SHADOW</DefineConstants>", "", StringComparison.Ordinal)
        });

        var violation = await repository.RunLocalAsync("main");

        AssertExitCode(violation, 1);
        var diagnostics = violation.StandardError.Split('\n')
            .Where(line => line.StartsWith("Path policy: ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, diagnostics.Length);
        AssertCaller(ordinarySource, "client/Client.csproj");
        AssertCaller(directSource, "tests/fixtures/docs-native-consumer/Direct/DocsNativeDirect.csproj");
        AssertCaller(transitiveSource, "tests/fixtures/docs-native-consumer/Transitive/DocsNativeTransitive.csproj");

        void AssertCaller(string path, string owner)
        {
            var diagnostic = Assert.Single(diagnostics, line => line.StartsWith($"Path policy: {path}:", StringComparison.Ordinal));
            Assert.Contains("Path.Combine", diagnostic, StringComparison.Ordinal);
            Assert.Contains($"Owner: {owner}|", diagnostic, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Operation_UsesSnapshotAndConfigurationSpecificConfigPackages()
    {
        if (OperatingSystem.IsWindows())
        {
            // The checked-in preparation runner uses Bash and a Git archive-to-tar pipeline; manifest unit coverage remains cross-platform.
            return;
        }

        const string packageProject = "tests/config-key-compatibility/packages/ConfigModeFixture/ConfigModeFixture.csproj";
        const string packageLock = "tests/config-key-compatibility/packages/ConfigModeFixture/packages.lock.json";
        const string packageSource = "tests/config-key-compatibility/packages/ConfigModeFixture/ModeApi.cs";
        const string candidateProject = "tests/config-key-compatibility/candidate-bootstrap/CandidateBootstrap.csproj";
        const string candidateSource = "tests/config-key-compatibility/candidate-bootstrap/Program.cs";
        const string basePackageApi = """
            namespace ConfigModeFixture;

            public static class ModeApi
            {
            #if DEBUG
                public static string DebugOnly() => "debug";
            #else
                public static string ReleaseOnly() => "release";
            #endif
                public static string BaseOnly() => "base";
            }
            """;
        const string baseCandidateSource = """
            using System.IO;
            using ConfigModeFixture;

            internal static class CandidateBootstrap
            {
                internal static string StablePath(string root, string child) => Path.Combine(root, child);

                internal static string SelectMode()
                {
            #if DEBUG
                    return ModeApi.DebugOnly() + ModeApi.BaseOnly();
            #else
                    return ModeApi.ReleaseOnly() + ModeApi.BaseOnly();
            #endif
                }
            }
            """;

        var checkout = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var runner = await File.ReadAllTextAsync(TestPathUtils.PathUnder(checkout, "scripts", "verify-config-compatibility.sh"));
        var baselineOverlay = await File.ReadAllTextAsync(TestPathUtils.PathUnder(checkout,
            "tests", "config-key-compatibility", "old-build", "Directory.Build.targets"));
        var inventory = "ForgeTrust.AppSurface.Config.ModeFixture\t" + packageProject + "\tFixtureConfigPackageVersion\n";

        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scripts/verify-config-compatibility.sh"] = runner,
            ["tests/config-key-compatibility/package-family.tsv"] = inventory,
            [packageProject] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <PackageId>ForgeTrust.AppSurface.Config.ModeFixture</PackageId>
                  </PropertyGroup>
                </Project>
                """,
            [packageLock] = """
                {
                  "version": 1,
                  "dependencies": {
                    "net10.0": {}
                  }
                }
                """,
            [packageSource] = basePackageApi,
            [candidateProject] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="ForgeTrust.AppSurface.Config.ModeFixture" Version="$(FixtureConfigPackageVersion)" />
                  </ItemGroup>
                </Project>
                """,
            [candidateSource] = baseCandidateSource,
        });

        await repository.CreateBranchAsync("config-package-modes", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tests/config-key-compatibility/baseline-commit.txt"] = (await repository.ReadBaseCommitAsync()) + "\n",
            ["tests/config-key-compatibility/old-build/Directory.Build.targets"] = baselineOverlay,
            [packageSource] = basePackageApi.Replace("BaseOnly", "HeadOnly", StringComparison.Ordinal),
            [candidateSource] = baseCandidateSource.Replace("BaseOnly", "HeadOnly", StringComparison.Ordinal),
        });

        var result = await repository.RunLocalAsync("main");

        AssertExitCode(result, 0);
        Assert.Contains("head Release: verified Config compatibility packages in ", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("base Release: verified Config compatibility packages in ", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("C# path policy passed.", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_AcceptsSafeBindingsAndShiftedLegacyPathsAcrossGitSnapshots()
    {
        await using var repository = await PathPolicyRepository.CreateWithLinkedSourceAsync(nestedOwner: false);

        await repository.CreateBranchAsync("safe-path-policy", SafeCandidateFiles());
        var safe = await repository.RunExecutableAsync(repository.OperationArguments("--base", "main"));

        AssertExitCode(safe, 0);
        Assert.Contains("head Release: evaluating 2 projects", safe.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("base Release: evaluating 2 projects", safe.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("head Release: evaluating 0 file-based entries", safe.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("base Release: evaluating 0 file-based entries", safe.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_UsesGitSnapshotsAndBoundPathSemanticsAcrossSourceKinds()
    {
        await using var repository = await PathPolicyRepository.CreateWithLinkedSourceAsync(nestedOwner: true);
        await repository.CreateBranchAsync("changed-path-policy", ViolatingCandidateFiles());
        var violation = await repository.RunPullRequestAsync(asProcess: true);

        AssertExitCode(violation, 1);
        Assert.Contains("head Release: evaluating 3 projects", violation.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("base Release: evaluating 3 projects", violation.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("head Release: evaluating 1 file-based entries", violation.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("base Release: evaluating 0 file-based entries", violation.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("src/ChangedProductionPaths.cs", violation.Output, StringComparison.Ordinal);
        Assert.Contains("src/GeneratedContextPaths.cs:13:", violation.Output, StringComparison.Ordinal);
        Assert.True(
            violation.Output.Contains("src/ChangedProductionPaths.cs:9:", StringComparison.Ordinal),
            $"Expected the changed Combine call at line 9 to be reported.{Environment.NewLine}{violation.Output}");
        Assert.Contains("src/ChangedProductionPaths.cs:17:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("Filesystem path argument at line 18.", violation.Output, StringComparison.Ordinal);
        Assert.Contains("src/ChangedProductionPaths.cs:23:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("Filesystem path argument at line 24.", violation.Output, StringComparison.Ordinal);
        Assert.Contains("src/ChangedProductionPaths.cs:27:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("src/ChangedProductionPaths.cs:32:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("Filesystem path argument at line 33.", violation.Output, StringComparison.Ordinal);
        Assert.Contains("GetFullPath", violation.Output, StringComparison.Ordinal);
        Assert.Contains("tests/ChangedTestPaths.cs", violation.Output, StringComparison.Ordinal);
        Assert.Contains("tests/ChangedTestPaths.cs:11:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("tests/ChangedTestPaths.cs:21:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("Use TestPathUtils.RelativePath, preserving every relative segment (\"fixtures\", \"report.json\").", violation.Output, StringComparison.Ordinal);
        Assert.Contains("src/ChangedAliasedPaths.cs", violation.Output, StringComparison.Ordinal);
        Assert.Contains("src/ChangedAliasedPaths.cs:7:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("src/ChangedAliasedPaths.cs:9:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("shared/LinkedPaths.cs", violation.Output, StringComparison.Ordinal);
        Assert.Contains("shared/LinkedPaths.cs:9:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("Filesystem path argument at line 10.", violation.Output, StringComparison.Ordinal);
        Assert.Contains("shared/LinkedPaths.cs:13:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("src/nested/NestedPaths.cs", violation.Output, StringComparison.Ordinal);
        var nested = Assert.Single(violation.StandardError.Split('\n'),
            line => line.StartsWith("Path policy: src/nested/NestedPaths.cs:8:", StringComparison.Ordinal));
        Assert.Contains("src/ForgeTrust.Production.csproj|net10.0|Release", nested, StringComparison.Ordinal);
        Assert.Contains("src/nested/ForgeTrust.Nested.csproj|net10.0|Release", nested, StringComparison.Ordinal);
        Assert.Contains("scripts/FileBased.cs", violation.Output, StringComparison.Ordinal);
        Assert.Contains("scripts/FileBased.cs:6:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("Filesystem path argument at line 7.", violation.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_ReportsACheckErrorForAMissingBase()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();

        var invalidBase = await repository.RunExecutableAsync(repository.OperationArguments("--base", "missing-target"));

        AssertExitCode(invalidBase, 2);
        Assert.Contains("Path policy check error:", invalidBase.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_BuildsTheReleaseSolutionAndComparesEveryLinkedOwnerToTheMergeBase()
    {
        const string linkedPath = "shared/Linked.cs";
        const string latePath = "shared/Late.cs";
        const string linkedSource = """
            namespace Fixture.Shared;
            public static class Linked
            {
                public static string Read(string root, string child) => root + child;
            }
            """;
        const string lateSource = """
            namespace Fixture.Shared;
            public static class Late
            {
                public static string Read(string root, string child) => root + child;
            }
            """;
        var files = BaselineDependencyFiles("lib/Lib.csproj", "linked/Owner.csproj");
        files["linked/packages.lock.json"] = EmptyPackageLock;
        files["linked/Owner.csproj"] = PathPolicyRepository.ClassLibraryProject(linkedSources: ["../shared/Linked.cs"])
            .Replace("</Project>", """
                <Target Name="AddLateSource" BeforeTargets="CoreCompile">
                  <ItemGroup><Compile Include="../shared/Late.cs" /></ItemGroup>
                </Target>
                </Project>
                """, StringComparison.Ordinal);
        // This owner is outside the solution and must still be checked.
        files["outside/Outside.csproj"] = PathPolicyRepository.ClassLibraryProject(linkedSources: ["../shared/Linked.cs"]);
        files["outside/Standalone.cs"] = "public class Standalone { }";
        files[linkedPath] = linkedSource;
        files[latePath] = lateSource;
        // The linked owner needs reconstruction for a target-added input. The library uses
        // the hosted compiler and its filtered build must pull in Types through the reference.
        files["lib/Existing.cs"] = "#warning Fixture diagnostic from hosted compilation\n" + files["lib/Existing.cs"];
        files["outside/packages.lock.json"] = EmptyPackageLock;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);

        var changedLinked = linkedSource.Replace("root + child", "System.IO.Path.Combine(root, child)", StringComparison.Ordinal);
        var changedLate = lateSource.Replace("root + child", "System.IO.Path.Join(root, child)", StringComparison.Ordinal);
        var changes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["app/App.csproj"] = PathPolicyRepository.ClassLibraryProject(),
            // A shifted finding still needs the committed predecessor even in a full scan.
            ["lib/Existing.cs"] = "// line added before an existing finding\n" + files["lib/Existing.cs"],
            [linkedPath] = changedLinked,
            [latePath] = changedLate,
        };
        // The target contains the same changes. Comparing against its tip would hide the findings.
        await repository.CreateBranchAsync("target", changes);
        await repository.CreateBranchAsync("candidate", changes);
        await repository.RestoreSolutionLockedAsync();

        var result = await repository.RunBuildSolutionAsync("target");

        AssertExitCode(result, 1);
        Assert.Contains("head Release: shared solution build", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("head Release: solution supplied 4 distinct requested files; 1 remaining for supplemental analysis",
            result.StandardOutput, StringComparison.Ordinal);
        Assert.True(Regex.IsMatch(result.StandardOutput,
                @"head Release: compiler-hosted analyzer accepted [1-9][0-9]* sources for lib/Lib\.csproj"),
            result.Output);
        Assert.Contains("head Release: scan complete", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("base Release: merge-base solution filter selected 2 project roots", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains(result.StandardOutput.Split('\n'), line =>
            line.Contains("base Release:", StringComparison.Ordinal)
            && line.Contains("Fixture diagnostic from hosted compilation", StringComparison.Ordinal));
        Assert.Contains("base Release: scan complete", result.StandardOutput, StringComparison.Ordinal);
        var linkedDiagnostic = Assert.Single(result.StandardError.Split('\n'),
            line => line.StartsWith("Path policy: " + linkedPath + ":", StringComparison.Ordinal));
        Assert.Contains("linked/Owner.csproj|net10.0|Release", linkedDiagnostic, StringComparison.Ordinal);
        Assert.Contains("outside/Outside.csproj|net10.0|Release", linkedDiagnostic, StringComparison.Ordinal);
        Assert.Contains(latePath + ":", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("lib/Existing.cs:", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("|Debug", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_BuildSolutionKeepsBaselineDependenciesWithOnlySupplementalOwners()
    {
        var files = BaselineDependencyFiles();
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.CreateBranchAsync("repair", new Dictionary<string, string>
        {
            ["app/App.csproj"] = PathPolicyRepository.ClassLibraryProject(),
        });
        await repository.RestoreSolutionLockedAsync();

        var result = await repository.RunBuildSolutionAsync("main");

        AssertExitCode(result, 0);
        Assert.Contains("base Release: merge-base solution filter selected 0 project roots",
            result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("base Release: scanning 1 compiler contexts, 1 distinct files", result.StandardOutput, StringComparison.Ordinal);
    }

    // The filtered and supplemental comparisons both require a dependency that has no finding
    // of its own. Only the filtered comparison puts the referencing library in the solution.
    private static Dictionary<string, string> BaselineDependencyFiles(params string[] additionalProjects)
    {
        var files = SolutionFixtureFiles(["types/Types.csproj", .. additionalProjects]);
        // This unrelated project is repaired by the PR. It must build at the head, but supplies
        // no baseline finding and must not prevent comparison of the actual predecessor.
        files["app/App.csproj"] = PathPolicyRepository.ClassLibraryProject().Replace("</Project>", """
            <Target Name="Unrelated" BeforeTargets="CoreCompile"><Error Text="Unused baseline project" /></Target>
            </Project>
            """, StringComparison.Ordinal);
        files["types/Types.csproj"] = PathPolicyRepository.ClassLibraryProject();
        files["types/packages.lock.json"] = EmptyPackageLock;
        files["types/Values.cs"] = """public static class Values { public const string Child = "legacy"; }""";
        files["lib/Lib.csproj"] = PathPolicyRepository.ClassLibraryProject().Replace("</Project>", """
            <ItemGroup><ProjectReference Include="../types/Types.csproj" /></ItemGroup>
            </Project>
            """, StringComparison.Ordinal);
        files["lib/packages.lock.json"] = """
            {"version":1,"dependencies":{"net10.0":{"types":{"type":"Project"}}}}
            """;
        files["lib/Existing.cs"] = """
            public static class Paths { public static string Read(string root) => Path.Combine(root, Values.Child); }
            """;
        return files;
    }

    [Theory]
    [InlineData("PathPolicyRules.cs", true)]
    [InlineData("PathPolicyRules.md", false)]
    public async Task Operation_VerifierSourceChangeRechecksUnchangedProjects(string fileName, bool expectScan)
    {
        var files = SolutionFixtureFiles();
        files["app/Existing.cs"] = PathPolicyRepository.LegacyProductionSource;
        const string project = "tools/ForgeTrust.AppSurface.Evidence.Validation/";
        files[project + "Verifier.csproj"] = PathPolicyRepository.ClassLibraryProject();
        files[project + fileName] = "// Before";
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.CreateBranchAsync("rules", new Dictionary<string, string> { [project + fileName] = "// After" });

        using var console = new FakeInMemoryConsole();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var code = await Program.RunAsync(repository.OperationArguments("--base", "main"), timeout.Token, console: console);

        Assert.True(code == 0, console.ReadErrorString());
        var messages = console.ReadOutputString();
        if (expectScan)
        {
            Assert.Contains("head Release: scanning 2 compiler contexts, 2 distinct files", messages, StringComparison.Ordinal);
            Assert.Contains("materializing base snapshot for 1 paths", messages, StringComparison.Ordinal);
        }
        else
            Assert.Contains("no affected source", messages, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_BuildSolutionRejectsInvalidChangedTextBeforeCompilation()
    {
        var files = SolutionFixtureFiles();
        files["app/Input.cs"] = "// original";
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.GitAsync("checkout", "--quiet", "-b", "invalid-text");
        await File.WriteAllBytesAsync(TestPathUtils.PathUnder(repository.Root, "app", "Input.cs"), [0x2f, 0x2f, 0xff]);
        await repository.GitCommitAsync("invalid UTF-8 in a comment");

        var result = await repository.RunBuildSolutionAsync("main");

        AssertExitCode(result, 2);
        Assert.Contains("Path policy check error:", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("materializing head snapshot", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_BuildSolutionRequiresAnOwnerForEveryTrackedSource()
    {
        var files = SolutionFixtureFiles();
        files["unowned/Clean.cs"] = "public static class Clean { public static int Value => 1; }";
        files["README.md"] = "Before";
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.CreateBranchAsync("documentation-only", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["README.md"] = "After",
        });

        // The ordinary local comparison has no affected C# files.
        var local = await repository.RunLocalAsync("main");
        AssertExitCode(local, 0);
        Assert.DoesNotContain("shared solution build", local.StandardOutput, StringComparison.Ordinal);

        await repository.RestoreSolutionLockedAsync();
        var full = await repository.RunBuildSolutionAsync("main");
        AssertExitCode(full, 2);
        Assert.Contains("Path policy could not obtain a C# context for 'unowned/Clean.cs'.",
            full.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_BindsStagedConsumerAndDomainToTheSharedCompilationAndRejectsDirtyCheckouts()
    {
        const string projectDirectory = "Config/ForgeTrust.AppSurface.Config.Testing/";
        const string project = projectDirectory + "ForgeTrust.AppSurface.Config.Testing.csproj";
        const string domain = "tests/config-package-consumer/fixtures/domain/DomainConfigs.cs";
        const string consumer = "tests/config-package-consumer/Program.cs";
        var files = SolutionFixtureFiles(project);
        files[project] = PathPolicyRepository.ClassLibraryProject();
        files[projectDirectory + "Source.cs"] = "public static class Source { }";
        files[projectDirectory + "packages.lock.json"] = EmptyPackageLock;
        files[domain] = """public static class Domain { public static string Root => "root"; }""";
        files[consumer] = """Console.WriteLine(Path.Combine(Domain.Root, "legacy"));""";
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.CreateBranchAsync("staged", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [consumer] = files[consumer] + "\n" + """Console.WriteLine(Path.Combine(Domain.Root, "new"));""",
        });
        await repository.RestoreSolutionLockedAsync();
        var result = await repository.RunBuildSolutionAsync("main");
        var violation = AssertSinglePathPolicyDiagnostic(result);
        Assert.Contains($"head Release: compiler-hosted analyzer accepted 1 sources for {project}", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains(consumer + ":2:", violation, StringComparison.Ordinal);
        Assert.Contains("fixture:tests/config-package-consumer", violation, StringComparison.Ordinal);

        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository.Root, "untracked.cs"), "// local changes");
        var dirty = await repository.RunBuildSolutionAsync("main");
        AssertExitCode(dirty, 2);
        Assert.Contains("clean checkout", dirty.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--assume-unchanged")]
    [InlineData("--skip-worktree")]
    public async Task Operation_BuildSolutionRejectsHiddenTrackedEditsBeforeBuilding(string flag)
    {
        var files = SolutionFixtureFiles();
        files["app/Existing.cs"] = PathPolicyRepository.LegacyProductionSource;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.GitAsync("update-index", flag, "--", "app/Existing.cs");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository.Root, "app", "Existing.cs"), "// hidden edit");

        var result = await repository.RunBuildSolutionAsync("HEAD");

        AssertExitCode(result, 2);
        Assert.Contains("assume-unchanged or skip-worktree", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("shared solution build", result.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Operation_BuildSolutionRejectsIgnoredCompilerSources(bool reconstruct)
    {
        var files = SolutionFixtureFiles();
        files[".gitignore"] += "Local.cs\n";
        files["app/Existing.cs"] = PathPolicyRepository.LegacyProductionSource;
        if (reconstruct)
            files["app/App.csproj"] = files["app/App.csproj"].Replace("</Project>",
                "<PropertyGroup><RunAnalyzers>false</RunAnalyzers></PropertyGroup></Project>", StringComparison.Ordinal);
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.RestoreSolutionLockedAsync();
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository.Root, "app", "Local.cs"),
            PathPolicyRepository.ShadowedPathSource.Replace("Fixture.Shadowed", "Fixture.Production", StringComparison.Ordinal));

        var result = await repository.RunBuildSolutionAsync("HEAD");

        AssertExitCode(result, 2);
        Assert.Contains("app/Local.cs", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("committed", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_ReleaseSelfComparisonPairsExistingFindingsWithLinkedExceptionsAndGeneratedDocuments()
    {
        var files = SolutionFixtureFiles();
        // Keep an unapproved legacy call in the same compilation as the linked, approved
        // occurrence. Both must survive a self-comparison, but only one has an exception.
        files["app/Existing.cs"] = PathPolicyRepository.LegacyProductionSource.Replace(
            "Fixture.Production", "Fixture.Unapproved", StringComparison.Ordinal);
        files["app/Patterns.cs"] = """
            using System.Text.RegularExpressions;
            public static partial class Patterns
            {
                [GeneratedRegex("abc")]
                public static partial Regex MatchAbc();
            }
            """;
        // The shared solution and the supplemental owner see different line endings.
        const string path = "src/ExistingPaths.cs";
        var linked = PathPolicyRepository.LegacyProductionSource.ReplaceLineEndings("\n");
        var call = Assert.Single(CSharpSyntaxTree.ParseText(linked).GetRoot().DescendantNodes()
            .OfType<InvocationExpressionSyntax>());
        files[".gitattributes"] = "src/ExistingPaths.cs text eol=crlf\n";
        files[path] = linked.ReplaceLineEndings("\r\n");
        files["app/App.csproj"] = PathPolicyRepository.ClassLibraryProject(linkedSources: ["../" + path]);
        files["outside/Outside.csproj"] = files["app/App.csproj"];
        files["outside/packages.lock.json"] = EmptyPackageLock;
        files[PathPolicyExceptions.RepositoryPath] = PathPolicyRepository.Allowlist(
            PathPolicyExceptions.Key("DynamicUnderBasePath", path, call));
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        var endings = await repository.GitAsync("ls-files", "--eol", "--", path);
        Assert.Contains("i/lf", endings, StringComparison.Ordinal);
        Assert.Contains("w/crlf", endings, StringComparison.Ordinal);
        await repository.RestoreSolutionLockedAsync();

        var result = await repository.RunBuildSolutionAsync("HEAD");

        AssertExitCode(result, 0);
        Assert.Contains("head Release: scanning 4 compiler contexts, 3 distinct files", result.StandardOutput,
            StringComparison.Ordinal);
        Assert.Contains("comparison completed with 0 violations", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("materializing base snapshot", result.StandardOutput, StringComparison.Ordinal);

        var pdb = TestPathUtils.PathUnder(repository.Root, "app", "bin", "Release", "net10.0", "App.pdb");
        using var stream = File.OpenRead(pdb);
        using var provider = MetadataReaderProvider.FromPortablePdbStream(stream);
        var reader = provider.GetMetadataReader();
        var documents = reader.Documents.Select(handle => reader.GetString(reader.GetDocument(handle).Name)).ToArray();
        var source = Assert.Single(documents, path => Path.GetFileName(path) == "Patterns.cs");
        var generated = Assert.Single(documents, path => Path.GetFileName(path) == "RegexGenerator.g.cs");
        var obj = TestPathUtils.PathUnder(Path.GetDirectoryName(source)!, "obj");
        Assert.StartsWith(obj + Path.DirectorySeparatorChar, generated, StringComparison.Ordinal);
        Assert.True(File.Exists(generated), generated);
    }

    [Fact]
    public async Task Operation_BuildSolutionIgnoresStaleGeneratorOutputDuringReconstruction()
    {
        var files = SolutionFixtureFiles();
        files["app/App.csproj"] = files["app/App.csproj"].Replace("</Project>",
            "<PropertyGroup><RunAnalyzers>false</RunAnalyzers></PropertyGroup></Project>", StringComparison.Ordinal);
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.CreateBranchAsync("candidate", new Dictionary<string, string>
        {
            ["app/Existing.cs"] = PathPolicyRepository.LegacyProductionSource,
        });
        await repository.RestoreSolutionLockedAsync();
        var generated = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, "app", "obj", "Release", "net10.0", "generated"));
        var stale = TestPathUtils.PathUnder(generated.FullName, "Old.g.cs");
        await File.WriteAllTextAsync(stale,
            PathPolicyRepository.ShadowedPathSource.Replace("Fixture.Shadowed", "Fixture.Production", StringComparison.Ordinal));

        var result = await repository.RunBuildSolutionAsync("main");

        Assert.Contains("app/Existing.cs:", AssertSinglePathPolicyDiagnostic(result), StringComparison.Ordinal);
        Assert.Contains("accepted 0 compiler-hosted analyzer reports", result.StandardOutput, StringComparison.Ordinal);
        Assert.True(File.Exists(stale));
    }

    [Fact]
    public async Task Operation_BuildSolutionRejectsRedirectedGeneratorOutput()
    {
        var files = SolutionFixtureFiles();
        files["app/Existing.cs"] = "public class Existing {}";
        files["app/App.csproj"] = files["app/App.csproj"].Replace("</Project>", """
            <Target Name="RedirectGeneratorOutput" BeforeTargets="CreateCompilerGeneratedFilesOutputPath">
              <PropertyGroup>
                <CompilerGeneratedFilesOutputPath>$(IntermediateOutputPath)redirected</CompilerGeneratedFilesOutputPath>
              </PropertyGroup>
            </Target>
            </Project>
            """, StringComparison.Ordinal);
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.RestoreSolutionLockedAsync();

        var result = await repository.RunBuildSolutionAsync("HEAD");

        AssertExitCode(result, 2);
        Assert.Contains("isolated capture directory", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_RejectsRetiredPathPolicyOptions()
    {
        await using var repository = PathPolicyRepository.CreateCommandDirectory();
        string[][] retiredOptions =
        [
            ["--phase", "plan"],
            ["--shard", "projects-Release"],
            ["--reports", "unused"],
        ];

        foreach (var options in retiredOptions)
        {
            var result = await repository.RunLocalAsync("main", options);
            AssertExitCode(result, 2);
            Assert.Contains(options[0], result.Output, StringComparison.Ordinal);
        }
    }

    private const string EmptyPackageLock = """
        {
          "version": 1,
          "dependencies": { "net10.0": {} }
        }
        """;

    /// <summary>Creates a small solution with locked restores and ignored build outputs.</summary>
    /// <param name="additionalProjects">Project paths to include alongside App. Other fixture projects stay outside the solution.</param>
    private static Dictionary<string, string> SolutionFixtureFiles(params string[] additionalProjects) => new(StringComparer.Ordinal)
    {
        ["global.json"] = TestSdkSelection.ReadRepositoryConfiguration(),
        [".gitignore"] = "bin/\nobj/\n",
        [RepositorySolution.FileName] = new XElement("Solution",
            additionalProjects.Prepend("app/App.csproj").Select(path => new XElement("Project", new XAttribute("Path", path)))).ToString(),
        ["app/App.csproj"] = PathPolicyRepository.ClassLibraryProject(),
        ["app/packages.lock.json"] = EmptyPackageLock,
    };

    [Fact]
    public async Task Operation_ReturnsTheCancellationExitCodeWhenAlreadyCancelled()
    {
        await using var repository = PathPolicyRepository.CreateCommandDirectory();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var cancellationExitCode = await Program.RunAsync(
            repository.OperationArguments("--base", "main"),
            cancelled.Token);

        Assert.Equal(130, cancellationExitCode);
    }

    [Fact]
    public async Task Operation_ReportsReleaseOnlyPathsAndUnapprovedCopiesOfShiftedOccurrences()
    {
        const string existingPath = "src/ReleaseOnlyExistingPaths.cs";
        const string existingSource = """
            using System.IO;

            internal static class ReleaseOnlyExistingPaths
            {
            #if !DEBUG
                internal static string Read(string root, string child) => Path.Combine(root, child);
            #endif
                internal static string Label() => "original";
            }
            """;
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles:
            new Dictionary<string, string>(StringComparer.Ordinal) { [existingPath] = existingSource });
        // Both files have the same Release owner. Pair the unchanged conditional call and
        // approve the shifted legacy call while requiring a finding for each new occurrence.
        var sourceRoot = CSharpSyntaxTree.ParseText(PathPolicyRepository.LegacyProductionSource).GetRoot();
        var source = Assert.Single(sourceRoot.DescendantNodes().OfType<InvocationExpressionSyntax>());
        var key = PathPolicyExceptions.Key("DynamicUnderBasePath", "src/ExistingPaths.cs", source);
        await repository.CreateBranchAsync("release-only-path-policy", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/ExistingPaths.cs"] = "// shifted legacy occurrence\n" + PathPolicyRepository.LegacyProductionSource.ReplaceLineEndings("\n").Replace(
                "        return existing;\n    }\n}",
                "        return existing;\n    }\n\n    public static string Copied(string root, string child) => Path.Combine(root, child);\n}",
                StringComparison.Ordinal),
            [PathPolicyExceptions.RepositoryPath] = PathPolicyRepository.Allowlist(key),
            [existingPath] = existingSource.Replace("original", "revised", StringComparison.Ordinal),
            ["src/ReleaseOnlyNewPaths.cs"] = """
                using System.IO;

                internal static class ReleaseOnlyNewPaths
                {
                #if !DEBUG
                    internal static string Read(string root, string child)
                    {
                        var path = $"{root}/{child}";
                        return File.ReadAllText(path);
                    }
                #endif
                }
                """,
        });

        var result = await repository.RunPullRequestAsync();

        const string added = "src/ReleaseOnlyNewPaths.cs";
        AssertProductionDiagnostics(result, [added, "src/ExistingPaths.cs"],
            path => path == added ? "HandBuiltPath.Interpolation" : "Path.Combine");
        var diagnostics = result.StandardError.Split("Path policy: ", StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(diagnostics, entry => entry.StartsWith("src/ExistingPaths.cs:14:", StringComparison.Ordinal));
        var diagnostic = Assert.Single(diagnostics, entry => entry.StartsWith(added + ":", StringComparison.Ordinal));
        Assert.Contains("Filesystem path argument at line", diagnostic, StringComparison.Ordinal);
        Assert.Contains("Owner: src/ForgeTrust.Production.csproj|", diagnostic, StringComparison.Ordinal);
        Assert.Contains("|Release", diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain("|Debug", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(existingPath, result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_HelpDocumentsThePathPolicyEntryPointAndExitCodes()
    {
        await using var repository = PathPolicyRepository.CreateCommandDirectory();

        var help = await repository.RunExecutableAsync(["path-policy", "--help"]);

        AssertExitCode(help, 0);
        Assert.Contains("path-policy --repository <value>", help.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("--event-file", help.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("--build-solution", help.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Exits 0 pass, 1 violation, 2 check error, 130 cancelled.", help.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_PassesWhenTheCommittedHeadIsItsOwnBase()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();

        var result = await repository.RunLocalAsync(await repository.ReadBaseCommitAsync());

        AssertExitCode(result, 0);
        Assert.Contains("no affected source or exception entries", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void ExceptionKeys_UseStableAnchorsForFieldInitializers()
    {
        const string source = """
            using System.IO;

            internal static class Paths
            {
                private static readonly string[] Files = { Path.Combine("root", "file.txt") };
            }
            """;

        static string GetKey(string text)
        {
            var call = Assert.Single(CSharpSyntaxTree.ParseText(text).GetRoot()
                .DescendantNodes().OfType<InvocationExpressionSyntax>());
            return PathPolicyExceptions.Key("Path.Combine", "src/Paths.cs", call);
        }

        Assert.Equal(GetKey(source), GetKey("// moved field initializer\n" + source));
    }

    [Fact]
    public void Exceptions_DistinguishMinimalRelativePathsFromLowercaseDriveRoots()
    {
        const string key = "path-policy-v1:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        static string Document(string key, string path) => $"""
            entries:
              - key: {key}
                category: DynamicUnderBasePath
                path: {path}
                reason: legacy platform path
            """;

        var minimalPath = Assert.Single(PathPolicyExceptions.Parse(Document(key, "x")).Entries);

        Assert.Equal("x", minimalPath.Path);
        var exception = Assert.Throws<InvalidOperationException>(() => PathPolicyExceptions.Parse(Document(key, "c:/src/Paths.cs")));
        Assert.Contains("normalized repository-relative path", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_RejectsRuleAndCompatibilityExceptionsForTheSameOccurrence()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();
        const string path = "src/ExistingPaths.cs";
        var source = Assert.Single(CSharpSyntaxTree.ParseText(PathPolicyRepository.LegacyProductionSource).GetRoot()
            .DescendantNodes().OfType<InvocationExpressionSyntax>());
        var ruleKey = PathPolicyExceptions.Key("Path.Combine", path, source);
        var compatibilityKey = PathPolicyExceptions.Key(PathPolicyExceptions.CompatibilityCategory, path, source);
        var allowlist = $$"""
            entries:
              - key: {{ruleKey}}
                category: Path.Combine
                path: {{path}}
                reason: reviewed rule-specific exception
              - key: {{compatibilityKey}}
                category: DynamicUnderBasePath
                path: {{path}}
                reason: reviewed compatibility exception
            """;
        await repository.CreateBranchAsync("duplicate-exception-identities", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PathPolicyExceptions.RepositoryPath] = allowlist,
        });

        var result = await repository.RunLocalAsync("main");

        AssertExitCode(result, 2);
        Assert.Contains("duplicates another exception for the same occurrence", result.StandardError, StringComparison.Ordinal);
    }

    // These files have the same owner and independent types. Compare each kind of edit in one
    // real Git range so the Release scan builds each snapshot just once for the whole group.
    [Fact]
    public async Task Operation_PairsLegacyCallsAcrossStatementEditsGuardsLineShiftsAndEncodings()
    {
        var originals = PairingSources.Originals();
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(originals);
        var edits = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PairingSources.Existing] = PathPolicyRepository.LegacyProductionSource.Replace(
                "existing", "normalized", StringComparison.Ordinal),
            [PairingSources.Control] = "// harmless line shift\n" + PairingSources.ControlSites.Replace(
                "var path = $\"{root}/{child}\";",
                "var path = $\"{root}/{child}\"; // tokens unchanged", StringComparison.Ordinal),
            [PairingSources.Guard] = PairingSources.Guarded.Replace("if (flag)", "if ((flag))", StringComparison.Ordinal),
            [PairingSources.Utf8] = "// Shifted\r" + PairingSources.EncodedUtf8,
            [PairingSources.Utf16] = "// Shifted\r" + PairingSources.EncodedUtf16,
            [PairingSources.Repeat] = PairingSources.Repeated.Replace(
                "var first = Path.Combine(root, child);\n        var second = Path.Combine(root, child);",
                "var first = Path.Combine (root, child); var second = Path.Combine (root, child);",
                StringComparison.Ordinal),
        };
        // A no-op replacement would quietly remove the corresponding file from the Git comparison.
        Assert.All(edits, edit => Assert.NotEqual(originals[edit.Key], edit.Value));
        await repository.CreateBranchAsync("legacy-edits", edits, utf16Path: PairingSources.Utf16);
        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 0);
        Assert.Contains("C# path policy passed.", result.StandardOutput, StringComparison.Ordinal);
        var completedScans = result.StandardOutput.Split('\n')
            .Where(line => line.StartsWith("C# path policy progress (+", StringComparison.Ordinal)
                && line.TrimEnd().EndsWith(": scan complete", StringComparison.Ordinal))
            .Select(line => line[(line.IndexOf("): ", StringComparison.Ordinal) + 3)..].TrimEnd())
            .ToArray();
        Assert.Equal(["head Release: scan complete", "base Release: scan complete"], completedScans);
        Assert.Contains("head Release: evaluating ", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("head Release: captured project context ", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("comparison completed with 0 violations", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(repository.Root, result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_ReportsEachNewSiblingMovedBranchSwitchArmAndChangedEncodedCall()
    {
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(PairingSources.Originals());
        var edits = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PairingSources.Existing] = PathPolicyRepository.LegacyProductionSource.Replace(
                "return existing;", "_ = Path.Combine(root, child);\nreturn existing + string.Empty;", StringComparison.Ordinal),
            [PairingSources.Move] = PairingSources.Moved.Replace(
                "return Path.Combine(root, child);", "return __MOVED__;", StringComparison.Ordinal)
                .Replace("return child;", "return Path.Combine(root, child);", StringComparison.Ordinal)
                .Replace("return __MOVED__;", "return child;", StringComparison.Ordinal),
            [PairingSources.Control] = PairingSources.ControlSites.Replace(
                "if (flag) { return Path.Combine(root, child); }\n        return child;",
                "if (flag) { return child; }\n        return Path.Combine(root, child);", StringComparison.Ordinal),
            [PairingSources.Guard] = PairingSources.Guarded.Replace(
                "0 when flag => Path.Combine(root, child),\n            0 => child,",
                "0 when flag => child,\n            0 => Path.Combine(root, child),", StringComparison.Ordinal),
            [PairingSources.Utf8] = ChangeArgument(PairingSources.EncodedUtf8),
            [PairingSources.Utf16] = ChangeArgument(PairingSources.EncodedUtf16),
        };
        await repository.CreateBranchAsync("new-occurrences", edits, utf16Path: PairingSources.Utf16);
        var result = await repository.RunLocalAsync("main");

        AssertProductionDiagnostics(result, edits.Keys,
            path => path is PairingSources.Utf8 or PairingSources.Utf16 ? "Path.Join" : "Path.Combine");
        Assert.Contains(PairingSources.Move + ":13:", result.StandardError, StringComparison.Ordinal);

        static string ChangeArgument(string text) => text.Replace("root, child", "root, \"updated.txt\"", StringComparison.Ordinal);
    }

    /// <summary>Independent legacy calls compiled together under a single production owner.</summary>
    private static class PairingSources
    {
        internal const string Existing = "src/ExistingPaths.cs";
        internal const string Move = "src/MovedPath.cs";
        internal const string Control = "src/ControlSitePaths.cs";
        internal const string Guard = "src/GuardedPaths.cs";
        internal const string Utf8 = "src/EncodedPaths.cs";
        internal const string Utf16 = "src/UnicodePaths.cs";
        internal const string Repeat = "src/RepeatedPaths.cs";

        /// <summary>Returns a fresh Git baseline for the harmless and diagnostic comparisons.</summary>
        internal static Dictionary<string, string> Originals() => new(StringComparer.Ordinal)
        {
            ["src/ForgeTrust.Production.csproj"] = PathPolicyRepository.ClassLibraryProject(),
            [Existing] = PathPolicyRepository.LegacyProductionSource,
            [Move] = Moved,
            [Control] = ControlSites,
            [Guard] = Guarded,
            [Utf8] = EncodedUtf8,
            [Utf16] = EncodedUtf16,
            [Repeat] = Repeated,
        };

        internal static readonly string Moved = """
            using System.IO;

            internal static class MovedPath
            {
                internal static string Select(string root, string child, bool flag)
                {
                    if (flag)
                    {
                        return Path.Combine(root, child);
                    }
                    else
                    {
                        return child;
                    }
                }
            }
            """.ReplaceLineEndings("\n");

        internal static readonly string ControlSites = """
            using System;
            using System.IO;

            internal static class ControlSitePaths
            {
                internal static void Loops(string root, string child, string[] children)
                {
                    var count = 0;
                    while (count < 1) { _ = Path.Combine(root, child); count++; }
                    count = 0;
                    do { _ = Path.Combine(root, child); count++; } while (count < 1);
                    for (var index = 0; index < 1; index++) { _ = Path.Combine(root, child); }
                    foreach (var item in children) { _ = Path.Combine(root, child); }
                }

                internal static string SwitchStatement(string root, string child, int selection)
                {
                    switch (selection)
                    {
                        case 0:
                        case 1:
                            return Path.Combine(root, child);
                        default:
                            return child;
                    }
                }

                internal static string SwitchExpression(string root, string child, int selection) => selection switch
                {
                    0 => Path.Combine(root, child),
                    1 => Path.Combine(root, child),
                    _ => child,
                };

                internal static string TernaryTrue(string root, string child, bool flag) =>
                    flag ? Path.Combine(root, child) : child;

                internal static string TernaryFalse(string root, string child, bool flag) =>
                    flag ? child : Path.Combine(root, child);

                internal static string TernaryCondition(string root, string child) =>
                    Path.Combine(root, child).Length > 0 ? child : "fallback";

                internal static string Catch(string root, string child)
                {
                    try { _ = int.Parse(child); }
                    catch (FormatException) { return Path.Combine(root, child); }
                    return child;
                }

                internal static string FilteredCatch(string root, string child)
                {
                    try { _ = int.Parse(child); }
                    catch (FormatException) when (child.Length > 0) { return Path.Combine(root, child); }
                    return child;
                }

                internal static bool ExistingSink(string root, string child)
                {
                    var path = $"{root}/{child}";
                    return File.Exists(path);
                }

                internal static string MoveSite(string root, string child, bool flag)
                {
                    if (flag) { return Path.Combine(root, child); }
                    return child;
                }
            }
            """.ReplaceLineEndings("\n");

        internal static readonly string Guarded = """
            using System.IO;
            internal static class GuardedPaths
            {
                internal static string Read(bool flag, int index, string root, string child)
                {
                    if (flag) return Path.Join(root, child);
                    return index switch
                    {
                        0 when flag => Path.Combine(root, child),
                        0 => child,
                        _ => child
                    };
                }
            }
            """.ReplaceLineEndings("\n");

        internal static readonly string EncodedUtf8 = """
            using System.IO;
            internal static class EncodedPaths
            {
                internal static string Read(string root, string child) => Path.Join(root, child);
            }
            """.ReplaceLineEndings("\r");

        internal static readonly string EncodedUtf16 = EncodedUtf8.Replace("EncodedPaths", "UnicodePaths", StringComparison.Ordinal);

        internal static readonly string Repeated = """
            using System.IO;

            namespace Fixture.Production;

            public static class RepeatedPaths
            {
                public static string Read(string root, string child)
                {
                    var first = Path.Combine(root, child);
                    var second = Path.Combine(root, child);
                    return first + second;
                }
            }
            """.ReplaceLineEndings("\n");
    }

    [Fact]
    public async Task Operation_RejectsAnAmbiguousSplitOfALegacyOccurrence()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();
        const string updated = """
            using System;
            using System.IO;

            namespace Fixture.Production;

            public static class ExistingPaths
            {
                public static string Existing(string root, string child)
                {
                    if (DateTime.UtcNow.Day == 1)
                    {
                        var existing = Path.Combine(root, child);
                        return existing;
                    }
                    else
                    {
                        var existing = Path.Combine(root, child);
                        return existing;
                    }
                }
            }
            """;
        await repository.CreateBranchAsync("ambiguous-legacy-split", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/ExistingPaths.cs"] = updated,
        });

        var result = await repository.RunLocalAsync("main");

        AssertExitCode(result, 2);
        Assert.Contains("could not match repeated occurrences in 'src/ExistingPaths.cs'", result.StandardError,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_ExceptionsSurviveLineShiftsButRejectBranchAndFilesystemBindingChanges()
    {
        const string branchPath = "src/BranchApproval.cs";
        var branchSource = """
            using System.IO;
            internal static class BranchApproval
            {
                internal static string Read(bool flag, string root, string child)
                {
                    if (flag) { return Path.Join(root, child); }
                    else { return child; }
                }
            }
            """.ReplaceLineEndings("\n");
        var call = Assert.Single(CSharpSyntaxTree.ParseText(branchSource).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>());
        var branchKey = PathPolicyExceptions.Key("Path.Join", branchPath, call);
        var branchApproval = $"""
            entries:
              - key: {branchKey}
                category: Path.Join
                path: {branchPath}
                reason: Approved only in the original branch.
            """;
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles: new Dictionary<string, string>
        {
            [branchPath] = branchSource,
            [PathPolicyExceptions.RepositoryPath] = branchApproval,
        });

        const string sinkPath = "src/PlatformPath.cs";
        const string sinkSource = """
            using System.IO;

            internal static class PlatformPath
            {
                internal static bool Exists(string root, string child)
                {
                    var path = $"{root}/{child}";
                    return File.Exists(path);
                }
            }
            """;
        await repository.CreateBranchAsync("sink-reports-exception-key", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [sinkPath] = sinkSource,
        });
        var reported = await repository.RunLocalAsync("main");
        AssertExitCode(reported, 1);
        var message = Assert.Single(reported.StandardError.Split('\n'), line =>
            line.Contains("use key path-policy-v1:", StringComparison.Ordinal));
        var sinkKey = message.Split(' ', StringSplitOptions.RemoveEmptyEntries).Single(word =>
            word.StartsWith("path-policy-v1:", StringComparison.Ordinal));
        var approvals = $$"""
            {{branchApproval}}
              - key: {{sinkKey}}
                category: HandBuiltPath.Interpolation
                path: {{sinkPath}}
                reason: Platform-specific input for the reviewed file lookup
            """;
        // Prove both keys survive a harmless edit together, then invalidate one at a time.
        await repository.CreateBranchAsync("shifted-approvals", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [branchPath] = "// Shifted\n" + branchSource,
            [sinkPath] = "// Shifted\n" + sinkSource,
            [PathPolicyExceptions.RepositoryPath] = approvals,
        });
        AssertExitCode(await repository.RunPullRequestAsync(), 0);

        var moved = branchSource.Replace("if (flag) { return Path.Join(root, child); }\n        else { return child; }",
            "if (flag) { return child; }\n        else { return Path.Join(root, child); }", StringComparison.Ordinal);
        Assert.NotEqual(branchSource, moved);
        await repository.CreateBranchAsync("different-site", new Dictionary<string, string> { [branchPath] = moved });
        var differentSite = await repository.RunPullRequestAsync();
        AssertExitCode(differentSite, 2);
        Assert.Contains($"exception '{branchKey}' is stale", differentSite.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("materializing base snapshot", differentSite.StandardOutput, StringComparison.Ordinal);

        await repository.CreateBranchAsync("sink-changed", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [sinkPath] = sinkSource.Replace("File.Exists", "Directory.Exists", StringComparison.Ordinal),
            [PathPolicyExceptions.RepositoryPath] = approvals,
        });
        var changed = await repository.RunLocalAsync("main");
        AssertExitCode(changed, 2);
        Assert.Contains($"exception '{sinkKey}' is stale", changed.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_ReportsGuidanceAndApprovesOnlyTheReviewedBindingAcrossLinkedOwners()
    {
        const string shared = "shared/Same.cs";
        const string distinct = "shared/Different.cs";
        const string assigned = "shared/BoundSink.cs";
        const string source = """
            #if USE_DIRECTORY
            using Filesystem = System.IO.Directory;
            #else
            using Filesystem = System.IO.File;
            #endif

            internal static class BoundSink
            {
                internal static bool Check(string root, string child)
                {
                    var path = $"{root}/{child}";
                    return Filesystem.Exists(path);
                }
            }
            """;
        string[] links = ["../" + shared, "../" + distinct, "../" + assigned];
        var project = PathPolicyRepository.ClassLibraryProject(linkedSources: links);
        var tests = PathPolicyRepository.ClassLibraryProject(isTestProject: true, linkedSources: links)
            .Replace("</PropertyGroup>", "<DefineConstants>USE_DIRECTORY</DefineConstants></PropertyGroup>",
                StringComparison.Ordinal);
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["z-production/Linked.Production.csproj"] = project,
                ["a-test/Linked.Tests.csproj"] = tests,
            });
        // Both projects bind Same to File. The other two sources bind to Directory only
        // under the test owner, once at a direct call and once through a local variable.
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [shared] = Caller("Same", "false"),
            [distinct] = Caller("Different", "USE_DIRECTORY"),
            [assigned] = source,
        };
        await repository.CreateBranchAsync("linked-helper-guidance", files);
        var reported = await repository.RunLocalAsync("main");

        AssertExitCode(reported, 1);
        Assert.DoesNotContain("materializing base snapshot", reported.StandardOutput, StringComparison.Ordinal);
        var diagnostics = reported.StandardError.Split("Path policy: ", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5, diagnostics.Length);
        var common = Assert.Single(diagnostics, entry => entry.StartsWith(shared + ":", StringComparison.Ordinal));
        var separate = diagnostics.Where(entry => entry.StartsWith(distinct + ":", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, separate.Length);
        Assert.All(diagnostics, entry => Assert.Single(entry.Split('\n'), line =>
            line.StartsWith("  For an intentional platform exception, use key path-policy-v1:", StringComparison.Ordinal)));
        AssertGuidance(common);
        AssertGuidance(string.Join("\n", separate));

        // Read the public diagnostics' keys. A File approval should cover both owners when
        // they agree and leave exactly the two Directory findings when their bindings differ.
        var approvals = files.Keys.Select(path =>
        {
            var file = Assert.Single(diagnostics, entry => entry.StartsWith(path + ":", StringComparison.Ordinal)
                && entry.Contains("Owner: z-production/Linked.Production.csproj|", StringComparison.Ordinal));
            var key = file.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Single(word => word.StartsWith("path-policy-v1:", StringComparison.Ordinal));
            return $"""
                  - key: {key}
                    category: HandBuiltPath.Interpolation
                    path: {path}
                    reason: Fixture approves the file lookup binding.
                """;
        });
        files[PathPolicyExceptions.RepositoryPath] = "entries:\n" + string.Join("\n", approvals);
        await repository.CreateBranchAsync("linked-file-approvals", files);

        var remaining = await repository.RunLocalAsync("main");

        AssertExitCode(remaining, 1);
        var unapproved = remaining.StandardError.Split("Path policy: ", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, unapproved.Length);
        foreach (var path in new[] { distinct, assigned })
        {
            var diagnostic = Assert.Single(unapproved, entry => entry.StartsWith(path + ":", StringComparison.Ordinal));
            Assert.Contains("Owner: a-test/Linked.Tests.csproj|", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("Owner: z-production/Linked.Production.csproj|", diagnostic, StringComparison.Ordinal);
        }

        static void AssertGuidance(string text)
        {
            var lines = text.Split('\n');
            var production = Assert.Single(lines,
                line => line.Contains("Owner: z-production/Linked.Production.csproj|", StringComparison.Ordinal));
            Assert.Contains("Use PathUtils.PathUnder, preserving the root and every child segment (root, file.txt).",
                production, StringComparison.Ordinal);
            var testOwner = Assert.Single(lines,
                line => line.Contains("Owner: a-test/Linked.Tests.csproj|", StringComparison.Ordinal));
            Assert.Contains("Use TestPathUtils.RelativePath, preserving every relative segment (root, file.txt).",
                testOwner, StringComparison.Ordinal);
        }

        static string Caller(string name, string condition) => $$"""
            #if {{condition}}
            using Filesystem = System.IO.Directory;
            #else
            using Filesystem = System.IO.File;
            #endif

            internal static class {{name}}
            {
                internal static bool Check()
                {
                    var root = "fixtures";
                    return Filesystem.Exists($"{root}/file.txt");
                }
            }
            """;
    }

    [Fact]
    public async Task Operation_RetainsOccurrenceOwnershipAcrossIndependentSourceAndProjectRenames()
    {
        // Each legacy call changes exactly one part of its identity. Changing both in the
        // same project could let one rename mapping conceal a missing mapping for the other.
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles: new Dictionary<string, string>
        {
            ["tests/Tests.csproj"] = PathPolicyRepository.ClassLibraryProject(isTestProject: true),
            ["tests/ExistingTests.cs"] = PathPolicyRepository.LegacyTestSource,
        });
        await repository.CreateBranchAsync("independent-renames", new Dictionary<string, string>
        {
            ["src/RenamedPaths.cs"] = PathPolicyRepository.LegacyProductionSource,
            ["tests/RenamedTests.csproj"] = PathPolicyRepository.ClassLibraryProject(isTestProject: true),
        }, removed: ["src/ExistingPaths.cs", "tests/Tests.csproj"]);

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 0);
        foreach (var snapshot in new[] { "base", "head" })
        {
            Assert.Contains($"{snapshot} Release: scanning 2 compiler contexts, 2 distinct files",
                result.StandardOutput, StringComparison.Ordinal);
            Assert.Contains($"{snapshot} Release: scheduling 2 project contexts: 0 ordered before nested builds, 1 batches",
                result.StandardOutput, StringComparison.Ordinal);
        }
        Assert.Contains("C# path policy passed.", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_UsesCompilerOwnershipForBroadChangesAndUnownedSources()
    {
        // Only the production owner sees the alias. The all-source-kinds test separately
        // exercises nested, test and file-based owners, each of which needs its own SDK work.
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(new Dictionary<string, string>
        {
            ["src/ForgeTrust.Production.csproj"] = PathPolicyRepository.ClassLibraryProject(
                linkedSources: ["../shared/LinkedPaths.cs"]),
            ["src/ExistingPaths.cs"] = PathPolicyRepository.LegacyProductionSource,
            ["src/GlobalUsings.cs"] = PathPolicyRepository.GlobalUsingsSource,
            ["src/ShadowedPath.cs"] = PathPolicyRepository.ShadowedPathSource,
            ["shared/LinkedPaths.cs"] = PathPolicyRepository.LegacyLinkedSource,
            ["unowned/LoosePaths.cs"] = PathPolicyRepository.UnownedSource,
        });

        await repository.CreateBranchAsync("root-props-change", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Directory.Build.props"] = "<Project />\n",
        });
        var rootProps = await repository.RunPullRequestAsync();
        AssertExitCode(rootProps, 0);

        await repository.CreateBranchAsync("global-using-change", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/GlobalUsings.cs"] = PathPolicyRepository.GlobalUsingsSource.Replace(
                "System.IO.Path", "Fixture.Shadowed.Path", StringComparison.Ordinal),
        });
        var globalUsings = await repository.RunPullRequestAsync();
        AssertExitCode(globalUsings, 0);

        await repository.CreateBranchAsync("changed-unowned-source", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["unowned/LoosePaths.cs"] = PathPolicyRepository.ChangedUnownedSource,
        });
        var changedUnowned = await repository.RunPullRequestAsync();
        AssertExitCode(changedUnowned, 2);
        Assert.Contains("Path policy could not obtain a C# context for 'unowned/LoosePaths.cs'.",
            changedUnowned.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_ProjectEditChecksNewAndExistingLinksWithoutExtendingAnException()
    {
        const string path = "shared/LinkedWithException.cs";
        const string newlyLinked = "unowned/NewlyLinkedPaths.cs";
        const string owner = "src/ForgeTrust.Production.csproj";
        const string source = """
            using System.IO;

            internal static class LinkedWithException
            {
                internal static string Approved() => Path.Join("fixtures", "approved.txt");
            #if ADD_FIXTURE
                internal static string NewlyBound() => Path.Join("fixtures", "newly-bound.txt");
            #endif
            }
            """;
        // Both sources are unchanged. One gains its first owner and the other gains a second
        // active call alongside an approved one, all from a single edit to that owner's project.
        const string existingLink = "../" + path;
        var approvedCall = CSharpSyntaxTree.ParseText(source).GetRoot()
            .DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        var key = PathPolicyExceptions.Key("Path.Join", path, approvedCall);
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [path] = source,
                [newlyLinked] = PathPolicyRepository.NewlyLinkedSource,
                [owner] = PathPolicyRepository.ClassLibraryProject(linkedSources: [existingLink]),
                [PathPolicyExceptions.RepositoryPath] = $$"""
                    entries:
                      - key: {{key}}
                        category: Path.Join
                        path: {{path}}
                        reason: Approve only the existing fixture path.
                    """,
            });
        await repository.CreateBranchAsync("project-enables-another-fixture-path", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [owner] = PathPolicyRepository.ClassLibraryProject(linkedSources: [existingLink, "../" + newlyLinked])
                .Replace("</PropertyGroup>", "<DefineConstants>ADD_FIXTURE</DefineConstants></PropertyGroup>", StringComparison.Ordinal),
        });

        var result = await repository.RunPullRequestAsync();

        AssertProductionDiagnostics(result, [path, newlyLinked], file => file == path ? "Path.Join" : "Path.Combine");
        Assert.Contains($"{path}:7:", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("newly-bound.txt", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("approved.txt", result.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Directory.Build.props")]
    [InlineData("Directory.Build.targets")]
    public async Task Operation_DirectoryBuildInputChangeRescansLinkedSourcesAndExternalImports(string input)
    {
        // Both input kinds can trigger repository-wide scans. Change just one per comparison,
        // and require findings from its own subtree and an explicit import outside that subtree.
        const string linked = """
            using System.IO;

            internal static class LinkedBuildInput
            {
                internal static string Existing() => Path.Join("fixtures", "legacy.txt");
            #if ADD_FIXTURE
                internal static string NewlyBound() => Path.Join("fixtures", "newly-bound.txt");
            #endif
            }
            """;
        var buildInput = $"owner/{input}";
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [buildInput] = "<Project />",
            ["owner/nested/LinkedOwner.csproj"] = PathPolicyRepository.ClassLibraryProject(
                linkedSources: ["../../shared/Linked.cs"]),
            ["shared/Linked.cs"] = linked,
            ["client/Client.csproj"] = $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <Import Project="../{buildInput}" />
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """,
            ["client/ImportedCaller.cs"] = linked,
        };
        var includeScript = input == "Directory.Build.props";
        if (includeScript)
        {
            files["owner/scripts/Entry.cs"] = """
                #:property TargetFramework=net10.0
                #:include ../../shared/Script.cs
                System.Console.WriteLine("fixture");
                """;
            files["shared/Script.cs"] = linked;
        }

        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.CreateBranchAsync("change-build-input", new Dictionary<string, string>
        {
            [buildInput] = """
                <Project>
                  <PropertyGroup><DefineConstants>$(DefineConstants);ADD_FIXTURE</DefineConstants></PropertyGroup>
                </Project>
                """,
        });

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 1);
        var diagnostics = result.StandardError.Split('\n')
            .Where(line => line.StartsWith("Path policy: ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(includeScript ? 3 : 2, diagnostics.Length);
        AssertNewCall("shared/Linked.cs", "owner/nested/LinkedOwner.csproj");
        AssertNewCall("client/ImportedCaller.cs", "client/Client.csproj");
        if (includeScript)
            AssertNewCall("shared/Script.cs", "owner/scripts/Entry.cs");

        void AssertNewCall(string path, string owner)
        {
            var diagnostic = Assert.Single(diagnostics, line =>
                line.StartsWith($"Path policy: {path}:7:", StringComparison.Ordinal));
            Assert.Contains("newly-bound.txt", diagnostic, StringComparison.Ordinal);
            Assert.Contains($"Owner: {owner}|", diagnostic, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Operation_ReportsExistingPathCombineWhenOnlyResponseFileChanges()
    {
        // Sibling scopes cannot select one another. Each linked source lives outside every
        // changed directory, so a missed deletion, rename or addition loses its own diagnostic.
        string[] owners = ["Added", "Modified", "Deleted", "Renamed", "Project"];
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Modified/Directory.Build.rsp"] = "-p:DefineConstants=BASELINE_FLAG",
            ["Deleted/Directory.Build.rsp"] = "-p:DefineConstants=Deleted",
            ["Renamed/Directory.Build.rsp"] = "-p:DefineConstants=Renamed",
        };
        foreach (var owner in owners)
            AddResponseOwner(files, owner, owner is "Deleted" or "Renamed" ? "!" + owner : owner);

        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.CreateBranchAsync("direct-response-changes", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Added/Directory.Build.rsp"] = "-p:DefineConstants=Added",
            ["Modified/Directory.Build.rsp"] = "-p:DefineConstants=Modified",
            ["Renamed/Directory.Build.rsp.disabled"] = files["Renamed/Directory.Build.rsp"],
            ["Project/nested/MSBuild.rsp"] = "-p:DefineConstants=Project",
        }, removed: ["Deleted/Directory.Build.rsp", "Renamed/Directory.Build.rsp"]);

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 1);
        var diagnostics = result.StandardError.Split('\n')
            .Where(line => line.StartsWith("Path policy: ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(owners.Length, diagnostics.Length);
        foreach (var owner in owners)
            AssertResponseDiagnostic(owner, Assert.Single(diagnostics,
                line => line.StartsWith($"Path policy: shared/{owner}.cs:", StringComparison.Ordinal)));

        // The two additions can batch in the base, the deletion and rename in the head.
        foreach (var snapshot in new[] { "base", "head" })
            Assert.Contains($"{snapshot} Release: scheduling 5 project contexts: 0 ordered before nested builds, 1 batches",
                result.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("settings.rsp")]
    [InlineData("settings.args")]
    [InlineData("settings", "settings.rsp")]
    public async Task Operation_ReportsExistingPathCombineWhenOnlyIndirectResponseInputChanges(
        string input, string? intermediate = null)
    {
        // Keep one edit per comparison. Any edit can trigger every automatic file containing an include.
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["owner/Directory.Build.rsp"] = "@" + (intermediate ?? input),
            [input] = "-p:DefineConstants=BASELINE_FLAG",
        };
        if (intermediate is not null)
            files[intermediate] = "@" + input;
        AddResponseOwner(files, "owner", "ENABLED");

        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.CreateBranchAsync("indirect-response-change", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [input] = "-p:DefineConstants=ENABLED",
        });

        var result = await repository.RunPullRequestAsync();

        AssertResponseDiagnostic("owner", AssertSinglePathPolicyDiagnostic(result));
    }

    private static void AddResponseOwner(Dictionary<string, string> files, string owner, string condition)
    {
        files[$"{owner}/nested/ResponseFileOwner.csproj"] = PathPolicyRepository.ClassLibraryProject(
            linkedSources: [$"../../shared/{owner}.cs"]);
        files[$"shared/{owner}.cs"] = $$"""
            using System.IO;

            internal static class ResponseFilePaths
            {
            #if {{condition}}
                internal static string Existing() => Path.Combine("fixtures", "active.txt");
            #endif
            }
            """;
    }

    private static void AssertResponseDiagnostic(string owner, string diagnostic)
    {
        Assert.Contains($"shared/{owner}.cs:6:", diagnostic, StringComparison.Ordinal);
        Assert.Contains("Path.Combine", diagnostic, StringComparison.Ordinal);
        Assert.Contains($"Owner: {owner}/nested/ResponseFileOwner.csproj|", diagnostic, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Operation_ReportsTheOwnerWhenAnIncludedFileDisappears(bool rename)
    {
        const string includedPath = "settings.args";
        const string branch = "missing-response-include";
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tests/ForgeTrust.Tests.csproj"] = PathPolicyRepository.ClassLibraryProject(isTestProject: true),
                ["tests/MSBuild.rsp"] = "@" + includedPath,
                [includedPath] = "-p:DefineConstants=FROM_INCLUDE",
            });
        if (rename)
            await repository.RenameFileBranchAsync(branch, includedPath, "renamed.args");
        else
            await repository.DeleteFileBranchAsync(branch, includedPath);

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 2);
        Assert.Contains("MSBuild item evaluation failed for 'tests/ForgeTrust.Tests.csproj'", result.StandardError,
            StringComparison.Ordinal);
        Assert.Contains("MSB1022", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_SkipsCompilationForChangesOutsideTheSourceScope()
    {
        // All fixture projects are below the root. Only Directory.Build.rsp applies recursively.
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles:
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["src/Directory.Build.rsp"] = "-p:DefineConstants=UNRELATED_RESPONSE",
            });
        await repository.CreateBranchAsync("unrelated-change", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["docs/README.md"] = "Updated documentation.",
            ["docs/.editorconfig"] = "root = true",
            ["MSBuild.rsp"] = "-p:DefineConstants=ROOT_ONLY",
        });

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 0);
        Assert.Contains("no affected source or exception entries", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_RescansCallersWhenAPartialMemberStopsShadowingPath()
    {
        const string field = "private static readonly LocalPath Path = new();";
        const string property = "private static LocalPath Path { get; } = new();";
        var originals = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/Directory.Build.props"] = """
                <Project>
                  <PropertyGroup><DefineConstants>ACTIVE_SHADOW</DefineConstants></PropertyGroup>
                </Project>
                """,
            ["unrelated/Unrelated.csproj"] = CompilerContextMustNotBuild,
        };
        var edits = new Dictionary<string, string>(StringComparer.Ordinal);
        var callers = new List<string>();

        // Separate type names and unchanged caller files make a missed rescan visible for each edit.
        AddCase("GuardedField", Guard(field), Guard(Rename(field)));
        AddCase("ChangedCondition", Guard(field), Guard(field, "INACTIVE_SHADOW"));
        AddCase("GuardedProperty", Guard(property), Guard(Rename(property)));
        AddCase("UnconditionalField", field, Rename(field));

        await using var repository = await PathPolicyRepository.CreateAsync(originals);
        await repository.CreateBranchAsync("remove-partial-shadow", edits);
        var result = await repository.RunPullRequestAsync();

        AssertProductionDiagnostics(result, callers, _ => "Path.Combine");

        static string Guard(string member, string symbol = "ACTIVE_SHADOW") => $"#if {symbol}\n{member}\n#endif";
        static string Rename(string member) => member.Replace("LocalPath Path", "LocalPath OtherPath", StringComparison.Ordinal);

        void AddCase(string name, string before, string after)
        {
            var caller = $"src/{name}Caller.cs";
            var declaration = $"src/{name}Declaration.cs";
            callers.Add(caller);
            originals[caller] = $$"""
                using System.IO;
                internal static partial class {{name}}
                {
                    internal static string Read(string root, string child) => Path.Combine(root, child);
                }
                """;
            originals[$"unrelated/{name}.cs"] = $"namespace Unrelated; internal static partial class {name} {{ }}";
            originals[declaration] = Declare(before);
            edits[declaration] = Declare(after);

            string Declare(string member) => $$"""
                internal static partial class {{name}}
                {
                    {{member}}
                    private sealed class LocalPath
                    {
                        internal string Combine(string root, string child) => child;
                    }
                }
                """;
        }
    }

    private static string CallerWithCombine(string name = "Caller", string parent = "LibraryBase") => $$"""
        using System.IO;
        public class {{name}} : {{parent}}
        {
            public string Read(string root) => Path.Combine(root, "child");
        }
        """;

    private static string LibraryWithConditionalPath(string condition, string type = "LibraryBase") => $$"""
        public class {{type}}
        {
        #if {{condition}}
            protected static class Path
            {
                public static string Combine(string root, string child) => root;
            }
        #endif
        }
        """;

    [Fact]
    public async Task Operation_BindsEachCallerWithItsOwnReferenceProperties()
    {
        static string ConsumerProject(string metadata = "", string targets = "") => $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Library/Library.csproj" {metadata} /></ItemGroup>
              {targets}
            </Project>
            """;

        const string chooseVariant = """
            <Target Name="ChooseLibraryVariant" BeforeTargets="AssignProjectConfiguration">
              <ItemGroup>
                <ProjectReference>
                  <AdditionalProperties>ShadowPath=$(MSBuildProjectName)</AdditionalProperties>
                </ProjectReference>
              </ItemGroup>
            </Target>
            """;
        // Keep rows in diagnostic order. Expected files are independent of the symbols used to build the fixture.
        (string Name, string Project, string? ImportedTargets, string Symbol, string ExpectedFile)[] variants =
        [
            ("ImportedTarget", ConsumerProject(targets: "<Import Project=\"Variant.targets\" />"),
                $"<Project>{chooseVariant}</Project>", "SHADOW_ImportedTarget", "Inverse.cs"),
            ("LocalTarget", ConsumerProject(targets: chooseVariant), null, "SHADOW_LocalTarget", "Inverse.cs"),
            ("Metadata", ConsumerProject(metadata: "AdditionalProperties=\"ShadowPath=Metadata\""), null, "SHADOW_Metadata", "Inverse.cs"),
            ("Ordinary", ConsumerProject(), null, "SHADOW", "Caller.cs"),
            ("RestoredImport", ConsumerProject(targets: """
                <Import Project="Variant.targets" Condition="Exists('$(BaseIntermediateOutputPath)project.assets.json')" />
                """), $"<Project>{chooseVariant}</Project>", "SHADOW_RestoredImport", "Inverse.cs"),
        ];
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Library/Library.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <DefineConstants Condition="'$(ShadowPath)' != ''">$(DefineConstants);SHADOW;SHADOW_$(ShadowPath)</DefineConstants>
                  </PropertyGroup>
                </Project>
                """,
        };

        // All five variants overwrite the same dependency path. A distinct symbol for every override
        // catches a caller reading another override's assembly, even if both override the ordinary build.
        var callers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, project, importedTargets, symbol, _) in variants)
        {
            files[$"{name}/{name}.csproj"] = project;
            if (importedTargets is not null)
                files[$"{name}/Variant.targets"] = importedTargets;
            files[$"Library/{name}Base.cs"] = LibraryWithConditionalPath(symbol, name + "Base");
            files[$"Library/{name}InverseBase.cs"] = LibraryWithConditionalPath("!" + symbol, name + "InverseBase");
            callers[$"{name}/Caller.cs"] = CallerWithCombine("Caller", name + "Base");
            callers[$"{name}/Inverse.cs"] = CallerWithCombine("Inverse", name + "InverseBase");
        }
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.CreateBranchAsync("reference-properties", callers);
        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 1);
        var diagnostics = result.StandardError.ReplaceLineEndings("\n").Split('\n')
            .Where(line => line.StartsWith("Path policy:", StringComparison.Ordinal)).ToArray();
        Assert.Equal(variants.Length, diagnostics.Length);
        for (var i = 0; i < variants.Length; i++)
            AssertBinding(diagnostics[i], variants[i].Name, variants[i].ExpectedFile);
        Assert.DoesNotContain("materializing base snapshot", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("head Release: evaluating 6 projects", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("head Release: evaluating 0 file-based entries", result.StandardOutput, StringComparison.Ordinal);

        static void AssertBinding(string diagnostic, string project, string file)
        {
            Assert.Contains($"{project}/{file}:", diagnostic, StringComparison.Ordinal);
            Assert.Contains("Path.Combine", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("|Debug", diagnostic, StringComparison.Ordinal);
            Assert.Contains($"{project}/{project}.csproj|net10.0|Release", diagnostic, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Operation_SelectingADependencyPreservesTheConsumersPathBinding()
    {
        const string caller = "consumer/Caller.cs";
        const string unrelated = "library/Other.cs";
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["library/Directory.Build.props"] = """
                    <Project>
                      <PropertyGroup Condition="'$(TargetFramework)' == 'net10.0'">
                        <DefineConstants>$(DefineConstants);EXPLICIT_FRAMEWORK</DefineConstants>
                      </PropertyGroup>
                    </Project>
                    """,
                ["library/Library.csproj"] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                    </Project>
                    """,
                ["library/LibraryBase.cs"] = LibraryWithConditionalPath("EXPLICIT_FRAMEWORK"),
                ["library/InverseBase.cs"] = LibraryWithConditionalPath("!EXPLICIT_FRAMEWORK", "InverseBase"),
                [unrelated] = "public class Other { }",
                ["consumer/Consumer.csproj"] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                      <ItemGroup><ProjectReference Include="../library/Library.csproj" /></ItemGroup>
                    </Project>
                    """,
            });

        // Opposite bindings in the same compiler invocation must produce exactly one finding.
        var changes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [caller] = CallerWithCombine(),
            ["consumer/Inverse.cs"] = CallerWithCombine("Inverse", "InverseBase"),
        };
        await repository.CreateBranchAsync("caller-only", changes);
        var alone = await repository.RunPullRequestAsync();
        var finding = AssertSinglePathPolicyDiagnostic(alone);
        Assert.Contains(caller + ":", finding, StringComparison.Ordinal);
        Assert.Contains("Path.Combine", finding, StringComparison.Ordinal);
        Assert.DoesNotContain("|Debug", finding, StringComparison.Ordinal);
        Assert.Contains("consumer/Consumer.csproj|net10.0|Release", finding, StringComparison.Ordinal);
        Assert.DoesNotContain("materializing base snapshot", alone.StandardOutput, StringComparison.Ordinal);

        changes[unrelated] = "public class Other { public int Value => 1; }";
        await repository.CreateBranchAsync("caller-and-dependency", changes);
        var together = await repository.RunPullRequestAsync();
        AssertExitCode(together, 1);
        Assert.DoesNotContain("materializing base snapshot", together.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(alone.StandardError, together.StandardError);
    }

    [Fact]
    public async Task Operation_PathNamedMembersInANonpartialTypeDoNotExpandTheRepository()
    {
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles: new Dictionary<string, string>
        {
            ["unrelated/Unrelated.csproj"] = CompilerContextMustNotBuild,
            ["unrelated/Anchor.cs"] = "internal static class Anchor { }"
        });
        await repository.CreateBranchAsync("add-record", new Dictionary<string, string>
        {
            ["src/SourceRecord.cs"] = """
                using System;

                internal delegate void SourceCallback();
                internal sealed record SourceRecord(string Path)
                {
                    internal event Action File { add { } remove { } }
                    internal string Directory() => Path;
                }
                """
        });

        AssertExitCode(await repository.RunPullRequestAsync(), 0);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 2)]
    public async Task Operation_RescansForGlobalJsonOnlyWhenItCanChangeTheCompiler(bool changesOtherSettings, int expected)
    {
        var sdk = await RunProcessAsync(TestDotnetHost.ResolveExisting(), ["--version"],
            TestPathUtils.FindRepoRoot(AppContext.BaseDirectory));
        AssertExitCode(sdk, 0);
        var version = sdk.StandardOutput.Trim();
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles: new Dictionary<string, string>
        {
            ["global.json"] = JsonSerializer.Serialize(new { sdk = new { version, rollForward = "disable" } }),
            ["unrelated/Unrelated.csproj"] = CompilerContextMustNotBuild,
            ["unrelated/Anchor.cs"] = "internal static class Anchor { }"
        });
        var selection = new { version, rollForward = "patch" };
        await repository.CreateBranchAsync("sdk-roll-forward", new Dictionary<string, string>
        {
            ["global.json"] = changesOtherSettings
                ? JsonSerializer.Serialize(new { sdk = selection, test = new { runner = "VSTest" } })
                : JsonSerializer.Serialize(new { sdk = selection }),
        });

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, expected);
        Assert.Equal(!changesOtherSettings,
            result.Output.Contains("SDK selection is unchanged by global.json", StringComparison.Ordinal));
        Assert.Equal(changesOtherSettings,
            result.Output.Contains("Path policy selected an unrelated project.", StringComparison.Ordinal));
    }

    private const string CompilerContextMustNotBuild = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
          <Target Name="RejectUnexpectedCompilerContext" BeforeTargets="CoreCompile">
            <Error Text="Path policy selected an unrelated project." />
          </Target>
        </Project>
        """;

    [Fact]
    public async Task Operation_RescansWhenAFrameworkShadowDeclarationBecomesInactive()
    {
        const string callerPath = "src/ConditionalCaller.cs";
        const string declarationPath = "src/ConditionalDeclaration.cs";
        const string caller = """
            using System.IO;
            namespace Fixture.Conditional;
            internal static class Caller
            {
                internal static string Read(string root, string child) => Path.Combine(root, child);
            }
            """;
        const string declaration = """
            namespace Fixture.Conditional;
            #if true
            internal static class Path
            {
                internal static string Combine(string root, string child) => child;
            }
            #endif
            """;
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles: new Dictionary<string, string>
        {
            [callerPath] = caller,
            [declarationPath] = declaration
        });
        await repository.CreateBranchAsync("disable-conditional-shadow", new Dictionary<string, string>
        {
            [declarationPath] = declaration.Replace("#if true", "#if false", StringComparison.Ordinal)
        });

        var result = await repository.RunPullRequestAsync();
        AssertExitCode(result, 1);
        Assert.Contains(callerPath + ":", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_RescansExistingSourcesWhenAGeneratorInputChanges()
    {
        const string path = "tools/Fixture.Generators/PathAliasGenerator.cs";
        const string callerPath = "generated-client/GeneratedAliasCaller.cs";
        const string source = """
            using Microsoft.CodeAnalysis;

            [Generator]
            public sealed class PathAliasGenerator : ISourceGenerator
            {
                public void Initialize(GeneratorInitializationContext context) { }
                public void Execute(GeneratorExecutionContext context) =>
                    context.AddSource("PathAlias.g.cs", "global using GeneratedPath = LocalPath;");
            }
            """;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["global.json"] = TestSdkSelection.ReadRepositoryConfiguration(),
                [path] = source,
                ["tools/Fixture.Generators/Fixture.Generators.csproj"] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                      <ItemGroup>
                        <Reference Include="Microsoft.CodeAnalysis" HintPath="$(MSBuildToolsPath)/Roslyn/bincore/Microsoft.CodeAnalysis.dll" />
                      </ItemGroup>
                    </Project>
                    """,
                ["generated-client/Client.csproj"] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                      <ItemGroup>
                        <ProjectReference Include="../tools/Fixture.Generators/Fixture.Generators.csproj"
                                          OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
                      </ItemGroup>
                    </Project>
                    """,
                [callerPath] = """
                    internal static class LocalPath
                    {
                        internal static string Combine(string root, string child) => child;
                    }
                    internal static class GeneratedAliasCaller
                    {
                        internal static string Read(string root, string child) => GeneratedPath.Combine(root, child);
                    }
                    """
            });
        var updated = source.Replace("= LocalPath;", "= System.IO.Path;", StringComparison.Ordinal);
        await repository.CreateBranchAsync("generator-input-change", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [path] = updated,
        });

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 1);
        Assert.Contains(callerPath + ":", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_PairsAShebangScriptWithItsCommentedHeadAndExpandsANewInclude()
    {
        const string script = "scripts/Entry.cs";
        const string included = "scripts/lib/Included.cs";
        // Pairing the legacy call requires a real owner in the shebang baseline. At the
        // head the SDK must find the directives past the leading comment and bind both files.
        const string original = """
            #!/usr/bin/env dotnet
            #:property TargetFramework=net10.0
            using System.IO;
            System.Console.WriteLine(Path.Combine(args[0], "existing.txt"));
            """;
        const string updated = """
            /* An authored title
               for the file-based entry point. */
            #:property TargetFramework=net10.0
            #:include lib/Included.cs
            using System.IO;
            System.Console.WriteLine(Path.Combine(args[0], "existing.txt"));
            System.Console.WriteLine(Path.Combine(args[0], "added.txt"));
            """;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [script] = original,
                [included] = """
                    using System.IO;
                    internal static class Included
                    {
                        internal static string Build(string root, string child) => Path.Combine(root, child);
                    }
                    """,
            });
        await repository.CreateBranchAsync("commented-file-based-owner", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [script] = updated,
        });

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 1);
        // The expanded entry is known at the head. The filtered predecessor must
        // still discover ownership before both sides compile their real includes.
        var timings = result.StandardOutput.Split('\n', StringSplitOptions.TrimEntries);
        Assert.DoesNotContain(timings, line => line.Contains("head Release: SDK Inventory ", StringComparison.Ordinal)
            && line.EndsWith(script, StringComparison.Ordinal));
        Assert.Contains(timings, line => line.Contains("base Release: SDK Inventory ", StringComparison.Ordinal)
            && line.EndsWith(script, StringComparison.Ordinal));
        Assert.Equal(2, timings.Count(line => line.Contains("SDK Individual ", StringComparison.Ordinal)
            && line.EndsWith(script, StringComparison.Ordinal)));
        var findings = result.StandardError.Split('\n')
            .Where(line => line.StartsWith("Path policy: ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, findings.Length);
        Assert.Contains(findings, line => line.StartsWith($"Path policy: {script}:7:", StringComparison.Ordinal));
        Assert.Contains(findings, line => line.StartsWith($"Path policy: {included}:4:", StringComparison.Ordinal));
        Assert.All(findings, line =>
        {
            Assert.Contains("Path.Combine", line, StringComparison.Ordinal);
            Assert.Contains("Owner: " + script + "|", line, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Operation_ReportsAnActualSdkCompilerBuildFailureAsACheckError()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();
        await repository.CreateBranchAsync("compiler-context-build-error", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/CompilerFailure.cs"] = """
                namespace Fixture.Production;

                public static class CompilerFailure
                {
                    public static void Fail() => MissingCompilerSymbol();
                }
                """,
        });

        var result = await repository.RunPullRequestAsync();

        output.WriteLine(result.StandardError);
        AssertExitCode(result, 2);
        Assert.Contains("Path policy check error:", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("SDK compiler-context acquisition failed for 'src/ForgeTrust.Production.csproj",
            result.StandardError, StringComparison.Ordinal);
        Assert.Contains("error CS0103", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_ReportsAnUnchangedCallReboundByRenamingAProjectType()
    {
        const string shadowFile = "src/FrameworkShadow.cs";
        const string callerFile = "src/ReboundPaths.cs";
        const string shadow = """
            namespace Fixture.Rebinding;
            internal static class Path
            {
                internal static string Combine(string root, string child) => root;
            }
            """;
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles:
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [shadowFile] = shadow,
                [callerFile] = """
                    using System.IO;
                    namespace Fixture.Rebinding;
                    internal static class ReboundPaths
                    {
                        internal static string Compose(string root, string child) => Path.Combine(root, child);
                    }
                    """,
            });
        await repository.CreateBranchAsync("renamed-framework-shadow", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [shadowFile] = shadow.Replace("class Path", "class PreviousPath", StringComparison.Ordinal),
        });

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 1);
        Assert.Contains(callerFile + ":", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("Path.Combine", result.StandardError, StringComparison.Ordinal);
    }

    private static IReadOnlyDictionary<string, string> SafeCandidateFiles()
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/ExistingPaths.cs"] = "// shifted legacy sibling\n" + PathPolicyRepository.LegacyProductionSource,
            ["tests/ExistingTestPaths.cs"] = "// shifted test sibling\n" + PathPolicyRepository.LegacyTestSource,
            ["src/GlobalUsings.cs"] = "global using PathAlias = Fixture.Shadowed.Path;\n",
            ["src/SafePaths.cs"] = """
                using ShadowPathAlias = Fixture.Shadowed.Path;
                using static Fixture.Shadowed.Path;

                namespace Fixture.Production;

                public static class SafePaths
                {
                    public static string UsePathHelper(string root, string child) =>
                        ForgeTrust.AppSurface.Core.PathUtils.PathUnder(root, child);

                    public static string UseShadowedAliases(string root, string child) =>
                        ShadowPathAlias.Combine(root, child) + Combine(root, child);

                    public static void OverwrittenInterpolation(string root, string child)
                    {
                        var path = $"{root}/{child}";
                        path = "fixed.txt";
                        _ = File.ReadAllText(path);
                    }

                    public static void ReassignedOnBothBranches(string root, string child, bool replace)
                    {
                        var path = $"{root}/{child}";
                        if (replace) path = "first.txt";
                        else path = "second.txt";
                        _ = File.ReadAllText(path);
                    }

                    public static void NonPathConsumers(string root, string child)
                    {
                        var message = $"{root}/{child}";
                        Console.WriteLine(message);
                        File.WriteAllText("display.txt", message);
                    }
                }
                """,
            ["src/PathHelperStub.cs"] = """
                namespace ForgeTrust.AppSurface.Core;

                public static class PathUtils
                {
                    public static string PathUnder(string root, params string[] segments) => root;
                }
                """,
            ["tests/SafeTestPaths.cs"] = """
                namespace Fixture.Tests;

                public static class SafeTestPaths
                {
                    public static string LiteralChild(string root) =>
                        ForgeTrust.AppSurface.Testing.TestPathUtils.PathUnder(root, "fixtures", "report.json");

                    public static string UseTestPathHelper(string root, string child) =>
                        ForgeTrust.AppSurface.Testing.TestPathUtils.PathUnder(root, child);

                    public static string NormalizeExistingPath(string path) => System.IO.Path.GetFullPath(path);
                }
                """,
            ["tests/PathHelperStub.cs"] = """
                namespace ForgeTrust.AppSurface.Testing;

                public static class TestPathUtils
                {
                    public static string PathUnder(string root, params string[] segments) => root;
                }
                """,
        };
    }

    private static IReadOnlyDictionary<string, string> ViolatingCandidateFiles()
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/ChangedProductionPaths.cs"] = """
                using System.IO;

                namespace Fixture.Production;

                public static class ChangedProductionPaths
                {
                    public static string ReadChangedArgument(string root, string child)
                    {
                        var fullPath = Path.Combine(
                            root,
                            child);
                        return File.ReadAllText(fullPath);
                    }

                    public static string ReadInterpolated(string root, string child)
                    {
                        var fullPath = $"{root}/{child}";
                        return File.ReadAllText(fullPath);
                    }

                    public static void CreateInterpolatedDirectory(string root, string child)
                    {
                        var directory = $"{root}/{child}";
                        Directory.CreateDirectory(directory);
                    }

                    public static string ResolveRelativeChild(string root) => Path.GetFullPath("settings.json", root);

                    public static string ReadBranchJoin(string root, string child, bool generated)
                    {
                        var path = "fixed.txt";
                        if (generated) path = $"{root}/{child}";
                        return File.ReadAllText(path);
                    }
                }
                """,
            ["src/GeneratedContextPaths.cs"] = """
                using System.Text.Json.Serialization;

                namespace Fixture.Production;

                [JsonSerializable(typeof(string))]
                internal partial class SampleContext : JsonSerializerContext
                {
                }

                public static class GeneratedContextPaths
                {
                    public static string Existing(string root) =>
                        Path.Join(root, SampleContext.Default.String.Type.Name);
                }
                """,
            ["src/ChangedAliasedPaths.cs"] = """
                using static System.IO.Path;

                namespace Fixture.Production;

                public static class ChangedAliasedPaths
                {
                    public static string LiteralCombine(string root) => PathAlias.Combine(root, "generated.json");

                    public static string LiteralJoin(string root) => Join(root, "events.log");
                }
                """,
            ["tests/ChangedTestPaths.cs"] = """
                using static System.IO.File;
                using static System.IO.Path;
                using PathAlias = System.IO.Path;

                namespace Fixture.Tests;

                public static class ChangedTestPaths
                {
                    public static string ReadJoinedPath(string root, string child)
                    {
                        var fullPath = Join(
                            root,
                            child);
                        return ReadAllText(fullPath);
                    }

                    public static string LiteralCombine(string root) => PathAlias.Combine(root, "fixture.json");

                    public static string LiteralJoin(string root) => Join(root, "report.json");

                    public static string RelativeLiteral() => Join("fixtures", "report.json");
                }
                """,
            ["shared/LinkedPaths.cs"] = """
                using System.IO;

                namespace Fixture.Shared;

                public static class LinkedPaths
                {
                    public static string Read(string root, string child)
                    {
                        var path = $"{root}/{child}";
                        return File.ReadAllText(path);
                    }

                    public static string ExistingViaAlias(string root, string child) => PathAlias.Combine(root, child);
                }
                """,
            ["src/nested/NestedPaths.cs"] = """
                using System.IO;

                namespace Fixture.Nested;

                public static class NestedPaths
                {
                    public static string Read(string root, string child) =>
                        File.ReadAllText(Path.Join(root, child));
                }
                """,
            ["scripts/FileBased.cs"] = """
                #:property TargetFramework=net10.0
                using System.IO;

                var root = args[0];
                var child = args[1];
                var path = $"{root}/{child}";
                Console.WriteLine(File.ReadAllText(path));
                """,
        };
    }

    /// <summary>Requires exactly one diagnostic for each expected path and no findings outside that set.</summary>
    private static void AssertProductionDiagnostics(PathPolicyProcessResult result, IReadOnlyCollection<string> paths,
        Func<string, string> expectedRule)
    {
        AssertExitCode(result, 1);
        var diagnostics = result.StandardError.Split('\n')
            .Where(line => line.StartsWith("Path policy: ", StringComparison.Ordinal)).ToArray();
        var expectedPaths = paths.Order(StringComparer.Ordinal).ToArray();
        var actualPaths = diagnostics.Select(line => line["Path policy: ".Length..].Split(':', 2)[0])
            .Order(StringComparer.Ordinal).ToArray();
        Assert.True(expectedPaths.SequenceEqual(actualPaths, StringComparer.Ordinal),
            $"Expected one diagnostic per path: {string.Join(", ", expectedPaths)}.{Environment.NewLine}"
            + $"Actual diagnostics:{Environment.NewLine}{string.Join(Environment.NewLine, diagnostics)}");
        foreach (var path in paths)
        {
            var finding = Assert.Single(diagnostics, line => line.StartsWith($"Path policy: {path}:", StringComparison.Ordinal));
            Assert.Contains(expectedRule(path), finding, StringComparison.Ordinal);
            Assert.Contains("Owner: src/ForgeTrust.Production.csproj", finding, StringComparison.Ordinal);
        }
    }

    private static string AssertSinglePathPolicyDiagnostic(PathPolicyProcessResult result)
    {
        AssertExitCode(result, 1);
        return Assert.Single(result.StandardError.ReplaceLineEndings("\n").Split('\n'),
            line => line.StartsWith("Path policy:", StringComparison.Ordinal));
    }

    private static void AssertExitCode(PathPolicyProcessResult result, int expected)
    {
        Assert.True(
            result.ExitCode == expected,
            $"Expected path-policy exit {expected}, got {result.ExitCode}.{Environment.NewLine}"
            + $"stdout:{Environment.NewLine}{result.StandardOutput}{Environment.NewLine}"
            + $"stderr:{Environment.NewLine}{result.StandardError}");
    }

    private sealed record PathPolicyProcessResult(int ExitCode, string StandardOutput, string StandardError)
    {
        internal string Output => StandardOutput + StandardError;
    }

    private sealed class PathPolicyRepository : IAsyncDisposable
    {
        private readonly string _scratch;

        private readonly HashSet<string> _basePaths;

        private PathPolicyRepository(string scratch, string root, IEnumerable<string> basePaths)
        {
            _scratch = scratch;
            _basePaths = new(basePaths, StringComparer.Ordinal) { PathPolicyExceptions.RepositoryPath };
            Root = root;
        }

        internal string Root { get; }

        /// <summary>Resolves the fixed baseline for fixtures that need its SHA outside a pull request.</summary>
        internal Task<string> ReadBaseCommitAsync() => GitAsync("rev-parse", "refs/heads/main");

        internal static string LegacyProductionSource => """
            using System.IO;

            namespace Fixture.Production;

            public static class ExistingPaths
            {
                public static string Existing(string root, string child)
                {
                    var existing = Path.Combine(root, child);
                    return existing;
                }
            }
            """;

        internal static string LegacyTestSource => """
            using System.IO;

            namespace Fixture.Tests;

            public static class ExistingTestPaths
            {
                public static string Existing(string root, string child)
                {
                    var existing = Path.Join(root, child);
                    return existing;
                }
            }
            """;

        internal static string LegacyLinkedSource => """
            namespace Fixture.Shared;

            public static class LinkedPaths
            {
                public static string Existing(string root, string child) => PathAlias.Combine(root, child);
            }
            """;

        internal static string GlobalUsingsSource => "global using PathAlias = System.IO.Path;\n";

        internal static string UnownedSource => """
            namespace Fixture.Unowned;

            public static class LoosePaths
            {
                public static string Existing(string root, string child) => root;
            }
            """;

        internal static string ChangedUnownedSource => """
            using System.IO;

            namespace Fixture.Unowned;

            public static class LoosePaths
            {
                public static string Existing(string root, string child) => Path.Combine(root, child);
            }
            """;

        internal static string NewlyLinkedSource => """
            using System.IO;

            namespace Fixture.Unowned;

            public static class NewlyLinkedPaths
            {
                public static string Existing(string root, string child) => Path.Combine(root, child);
            }
            """;

        internal static string ShadowedPathSource => """
            namespace Fixture.Shadowed;

            public static class Path
            {
                public static string Combine(string root, string child) => root + child;
                public static string Join(string root, string child) => root + child;
            }
            """;

        internal static string Allowlist(string key) => $"""
            entries:
              - key: {key}
                category: DynamicUnderBasePath
                path: src/ExistingPaths.cs
                reason: The fixture approves its original legacy occurrence.
            """;

        /// <summary>
        /// Creates a single production project with a legacy occurrence. Extra files can add source
        /// or build inputs. Use <see cref="CreateFromFilesAsync"/> when a case defines its own owners.
        /// </summary>
        internal static Task<PathPolicyRepository> CreateAsync(IReadOnlyDictionary<string, string>? additionalBaseFiles = null)
        {
            var files = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["src/ForgeTrust.Production.csproj"] = ClassLibraryProject(),
                ["src/ExistingPaths.cs"] = LegacyProductionSource,
            };
            if (additionalBaseFiles is not null)
                foreach (var (path, content) in additionalBaseFiles)
                    files.Add(path, content);

            return CreateFromFilesAsync(files);
        }

        /// <summary>
        /// Links the alias consumer into the production project. Only the multi-owner diagnostics
        /// need a nested project and its ordering restores in both snapshots.
        /// </summary>
        /// <param name="nestedOwner">Also compile the linked and nested sources under a second owner.</param>
        internal static Task<PathPolicyRepository> CreateWithLinkedSourceAsync(bool nestedOwner)
        {
            var files = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["src/ForgeTrust.Production.csproj"] = ClassLibraryProject(linkedSources: ["../shared/LinkedPaths.cs"]),
                ["tests/ForgeTrust.Tests.csproj"] = ClassLibraryProject(isTestProject: true),
                ["src/ExistingPaths.cs"] = LegacyProductionSource,
                ["src/GlobalUsings.cs"] = GlobalUsingsSource,
                ["src/ShadowedPath.cs"] = ShadowedPathSource,
                ["tests/ExistingTestPaths.cs"] = LegacyTestSource,
                ["shared/LinkedPaths.cs"] = LegacyLinkedSource,
            };
            if (nestedOwner)
            {
                files["src/nested/ForgeTrust.Nested.csproj"] = ClassLibraryProject(
                    linkedSources: ["../../shared/LinkedPaths.cs", "../GlobalUsings.cs", "../ShadowedPath.cs"]);
                files["src/nested/NestedPaths.cs"] = """
                    namespace Fixture.Nested;

                    public static class NestedPaths
                    {
                        public static string Existing(string root) => root;
                    }
                    """;
            }
            return CreateFromFilesAsync(files);
        }

        /// <summary>Creates private scratch for help, parser failures and cancellation before repository access.</summary>
        /// <remarks>Use a committed fixture for any check that reads Git history or evaluates a project.</remarks>
        internal static PathPolicyRepository CreateCommandDirectory() => CreateDirectory([]);

        private static PathPolicyRepository CreateDirectory(IEnumerable<string> basePaths)
        {
            var scratch = Directory.CreateTempSubdirectory("appsurface-repository-path-policy-").FullName;
            var root = TestPathUtils.PathUnder(scratch, "repository");
            Directory.CreateDirectory(root);
            return new PathPolicyRepository(scratch, root, basePaths);
        }

        /// <summary>
        /// Commits only the supplied repository-relative files plus an empty allowlist if absent.
        /// Extra scripts require SDK evaluation on every scan. An unrelated nested project can
        /// force a second inventory and ordering restores even for otherwise independent callers.
        /// </summary>
        internal static async Task<PathPolicyRepository> CreateFromFilesAsync(IReadOnlyDictionary<string, string> files)
        {
            var fixture = CreateDirectory(files.Keys);
            if (!files.ContainsKey("global.json"))
                await fixture.WriteAsync("global.json", TestSdkSelection.ReadRepositoryConfiguration());
            if (!files.ContainsKey(PathPolicyExceptions.RepositoryPath))
                await fixture.WriteAsync(PathPolicyExceptions.RepositoryPath, "entries: []\n");
            foreach (var (relativePath, content) in files)
                await fixture.WriteAsync(relativePath, content);

            await fixture.GitAsync("init", "--quiet", "--initial-branch=main", "--template=");
            await fixture.GitAsync("add", "--all");
            await fixture.GitCommitAsync("base path-policy repository");
            return fixture;
        }

        /// <summary>
        /// Commits the supplied edits on a branch from the fixture baseline. Files use UTF-8 unless
        /// their repository-relative path matches <paramref name="utf16Path"/>, which selects UTF-16 with a BOM.
        /// Supply tracked paths in <paramref name="removed"/> for mixed edits. Git detects renames by content.
        /// </summary>
        internal async Task CreateBranchAsync(string branch, IReadOnlyDictionary<string, string> files,
            string? utf16Path = null, IReadOnlyCollection<string>? removed = null)
        {
            await GitAsync("checkout", "--quiet", "-B", branch, "main");
            if (removed is { Count: > 0 })
                await GitAsync(["rm", "--", .. removed]);
            foreach (var (relativePath, content) in files)
                await WriteAsync(relativePath, content, relativePath == utf16Path ? Encoding.Unicode : null);
            // Every branch starts at main. Only additions require a separate staging process.
            if (!files.Keys.All(_basePaths.Contains))
                await GitAsync("add", "--all");
            await GitCommitAsync(branch);
        }

        internal async Task RenameFileBranchAsync(string branch, string oldPath, string newPath)
        {
            await GitAsync("checkout", "--quiet", "-B", branch, "main");
            await GitAsync("mv", oldPath, newPath);
            await GitCommitAsync(branch);
        }

        /// <summary>Branches from the fixture baseline and commits only the deletion of a tracked file.</summary>
        internal async Task DeleteFileBranchAsync(string branch, string path)
        {
            await GitAsync("checkout", "--quiet", "-B", branch, "main");
            await GitAsync("rm", path);
            await GitCommitAsync(branch);
        }

        /// <summary>Runs the local comparison through the validator parser with a fresh console.</summary>
        /// <param name="target">The base supplied to the local comparison.</param>
        /// <param name="options">Additional option tokens for parser checks, empty for ordinary comparisons.</param>
        internal Task<PathPolicyProcessResult> RunLocalAsync(string target, params string[] options) =>
            RunCommandAsync(OperationArguments(["--base", target, .. options]));

        /// <summary>Runs the full tracked-source check using the optional solution build switch.</summary>
        internal async Task<PathPolicyProcessResult> RunBuildSolutionAsync(string target)
        {
            using var console = new FakeInMemoryConsole();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var code = await Program.RunAsync(OperationArguments("--base", target, "--build-solution"),
                timeout.Token, console: console);
            return new(code, console.ReadOutputString(), console.ReadErrorString());
        }

        /// <summary>Restores the committed fixture in locked mode before the shared build.</summary>
        internal async Task RestoreSolutionLockedAsync()
        {
            // These tiny solutions need only one MSBuild node. A reusable Windows worker can
            // keep the buffered command's output pipes open past the end of the restore.
            var solution = await RunProcessAsync(TestDotnetHost.ResolveExisting(),
                ["restore", RepositorySolution.FileName, "--locked-mode", "--disable-build-servers", "-m:1"], Root);
            AssertExitCode(solution, 0);
            var status = await GitAsync("status", "--porcelain");
            Assert.Empty(status);
        }

        internal async Task<PathPolicyProcessResult> RunPullRequestAsync(bool asProcess = false)
        {
            var commits = (await GitAsync("rev-parse", "refs/heads/main", "HEAD"))
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, commits.Length);
            var eventPath = TestPathUtils.PathUnder(_scratch, "pull-request-event.json");
            var eventJson = JsonSerializer.Serialize(new
            {
                pull_request = new
                {
                    @base = new { sha = commits[0] },
                    head = new { sha = commits[1] },
                },
            });
            await File.WriteAllTextAsync(eventPath, eventJson);
            var arguments = OperationArguments(
                "--event-file", eventPath,
                "--event-name", "pull_request");
            return asProcess ? await RunExecutableAsync(arguments) : await RunCommandAsync(arguments);
        }

        // Reuse the validator runtime and Roslyn assemblies across comparisons. Each invocation still
        // parses its arguments and owns its console, Git snapshots, SDK processes and scratch outputs.
        private static async Task<PathPolicyProcessResult> RunCommandAsync(string[] arguments)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            using var console = new FakeInMemoryConsole();
            var exitCode = await Program.RunAsync(arguments, timeout.Token, console: console);
            timeout.Token.ThrowIfCancellationRequested();
            return new PathPolicyProcessResult(exitCode, console.ReadOutputString(), console.ReadErrorString());
        }

        internal string[] OperationArguments(params string[] comparisonArguments)
        {
            return
            [
                "path-policy",
                "--repository", Root,
                .. comparisonArguments,
                "--dotnet", TestDotnetHost.ResolveExisting(),
            ];
        }

        internal Task<PathPolicyProcessResult> RunExecutableAsync(IReadOnlyList<string> arguments) =>
            RunProcessAsync(TestDotnetHost.ResolveExisting(), [typeof(Program).Assembly.Location, .. arguments], Root);

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            if (Directory.Exists(_scratch)) NativeEvidenceTestDirectory.Delete(_scratch);
        }

        private async Task WriteAsync(string relativePath, string contents, Encoding? encoding = null)
        {
            var path = TestPathUtils.PathUnder(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (encoding is null)
                await File.WriteAllTextAsync(path, contents);
            else
                await File.WriteAllTextAsync(path, contents, encoding);
        }

        /// <summary>Runs Git in this test's temporary checkout and requires a successful exit.</summary>
        internal async Task<string> GitAsync(params string[] arguments)
        {
            var result = await RunProcessAsync("git", arguments, Root);
            AssertExitCode(result, 0);
            return result.StandardOutput.Trim();
        }

        /// <summary>Commits staged and tracked fixture changes with the disposable repository's author.</summary>
        internal Task<string> GitCommitAsync(string message) => GitAsync(
            "-c", "user.name=AppSurface path policy tests",
            "-c", "user.email=appsurface-path-policy@example.invalid",
            "-c", "commit.gpgsign=false", "-c", "maintenance.auto=false", "-c", "gc.auto=0",
            "commit", "--quiet", "--all", "-m", message);

        /// <summary>Creates a net10.0 SDK project with optional test classification and project-relative source links.</summary>
        internal static string ClassLibraryProject(bool isTestProject = false, params string[] linkedSources)
        {
            var linkedItems = linkedSources.Length == 0
                ? string.Empty
                : string.Join(Environment.NewLine, linkedSources.Select(source =>
                    $"    <Compile Include=\"{source}\" Link=\"{Path.GetFileName(source)}\" />"));
            var linkedItemGroup = linkedSources.Length == 0
                ? string.Empty
                : $"  <ItemGroup>{Environment.NewLine}{linkedItems}{Environment.NewLine}  </ItemGroup>";
            return $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <IsTestProject>{isTestProject.ToString().ToLowerInvariant()}</IsTestProject>
                  </PropertyGroup>
                {linkedItemGroup}
                </Project>
                """;
        }
    }

    private static async Task<PathPolicyProcessResult> RunProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
        };
        var command = CliWrap.Cli.Wrap(executable)
            .WithArguments(arguments)
            .WithWorkingDirectory(workingDirectory)
            .WithEnvironmentVariables(environment)
            .WithValidation(CliWrap.CommandResultValidation.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            var result = await command.ExecuteBufferedAsync(timeout.Token);
            return new PathPolicyProcessResult(result.ExitCode, result.StandardOutput, result.StandardError);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"Process '{executable}' exceeded the five-minute test limit.");
        }
    }
}
