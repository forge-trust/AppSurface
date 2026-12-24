using System.Reflection.Metadata;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CliWrap.Buffered;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection(AspireTestCollectionOrderer.RepositoryPathPolicyCollectionName)]
public sealed class RepositoryPathPolicyTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("TestHost", "path-policy-a")]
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
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_RescansDocsConsumersAfterAnEditToTheDocsProject()
    {
        const string docsProject = "Web/ForgeTrust.AppSurface.Docs/ForgeTrust.AppSurface.Docs.csproj";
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
            [docsProject] = project,
            ["Web/ForgeTrust.AppSurface.Docs/ConditionalDeclaration.cs"] = """
                namespace ReferencedBinding;
                #if INCLUDE_SHADOW
                public static class Path
                {
                    public static string Combine(string root, string child) => child;
                }
                #endif
                """,
            [directSource] = caller,
            [transitiveSource] = caller,
        });
        await repository.CreateBranchAsync("remove-docs-path-binding", new Dictionary<string, string>
        {
            [docsProject] = project.Replace("<DefineConstants>INCLUDE_SHADOW</DefineConstants>", "", StringComparison.Ordinal)
        });

        var violation = await repository.RunLocalAsync("main");

        AssertExitCode(violation, 1);
        Assert.Contains(directSource + ":", violation.StandardError, StringComparison.Ordinal);
        Assert.Contains(transitiveSource + ":", violation.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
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
            ["tests/config-key-compatibility/baseline-commit.txt"] = repository.BaseCommit + "\n",
            ["tests/config-key-compatibility/old-build/Directory.Build.targets"] = baselineOverlay,
            [packageSource] = basePackageApi.Replace("BaseOnly", "HeadOnly", StringComparison.Ordinal),
            [candidateSource] = baseCandidateSource.Replace("BaseOnly", "HeadOnly", StringComparison.Ordinal),
        });

        var result = await repository.RunLocalAsync("main");

        AssertExitCode(result, 0);
        Assert.Contains("C# path policy passed.", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_UsesGitSnapshotsAndBoundPathSemanticsAcrossSourceKinds()
    {
        await using var repository = await PathPolicyRepository.CreateWithAllSourceKindsAsync();

        await repository.CreateBranchAsync("safe-path-policy", SafeCandidateFiles());
        var safe = await repository.RunLocalAsync("main");

        AssertExitCode(safe, 0);

        await repository.CreateBranchAsync("changed-path-policy", ViolatingCandidateFiles());
        var violation = await repository.RunPullRequestAsync();

        AssertExitCode(violation, 1);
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
        Assert.Contains("src/nested/NestedPaths.cs:8:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("scripts/FileBased.cs", violation.Output, StringComparison.Ordinal);
        Assert.Contains("scripts/FileBased.cs:6:", violation.Output, StringComparison.Ordinal);
        Assert.Contains("Filesystem path argument at line 7.", violation.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_ReportsACheckErrorForAMissingBase()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();

        var invalidBase = await repository.RunLocalAsync("missing-target");

        AssertExitCode(invalidBase, 2);
        Assert.Contains("Path policy check error:", invalidBase.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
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
        var files = SolutionFixtureFiles("lib/Lib.csproj");
        files["app/App.csproj"] = PathPolicyRepository.ClassLibraryProject(linkedSources: ["../shared/Linked.cs"])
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
        // App needs reconstruction for a target-added input. A second project exercises compiler reuse.
        files["lib/Existing.cs"] = PathPolicyRepository.LegacyProductionSource;
        files["lib/Lib.csproj"] = PathPolicyRepository.ClassLibraryProject();
        files["lib/packages.lock.json"] = EmptyPackageLock;
        files["outside/packages.lock.json"] = EmptyPackageLock;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);

        var changedLinked = linkedSource.Replace("root + child", "System.IO.Path.Combine(root, child)", StringComparison.Ordinal);
        var changedLate = lateSource.Replace("root + child", "System.IO.Path.Join(root, child)", StringComparison.Ordinal);
        var changes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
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
        Assert.Contains("head Release: solution supplied 3 distinct requested files; 1 remaining for supplemental analysis",
            result.StandardOutput, StringComparison.Ordinal);
        Assert.True(Regex.IsMatch(result.StandardOutput,
                @"head Release: compiler-hosted analyzer accepted [1-9][0-9]* sources for lib/Lib\.csproj"),
            result.Output);
        Assert.Contains("head Release: scan complete", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("base Release: merge-base solution filter selected 2 project roots", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("base Release: scan complete", result.StandardOutput, StringComparison.Ordinal);
        var linkedDiagnostic = Assert.Single(result.StandardError.Split('\n'),
            line => line.StartsWith("Path policy: " + linkedPath + ":", StringComparison.Ordinal));
        Assert.Contains("app/App.csproj|net10.0|Release", linkedDiagnostic, StringComparison.Ordinal);
        Assert.Contains("outside/Outside.csproj|net10.0|Release", linkedDiagnostic, StringComparison.Ordinal);
        Assert.Contains(latePath + ":", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("lib/Existing.cs:", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("|Debug", result.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_BuildSolutionKeepsBaselineDependenciesAndSupplementalOwners(bool inSolution)
    {
        var files = inSolution
            ? SolutionFixtureFiles("types/Types.csproj", "consumer/Consumer.csproj")
            : SolutionFixtureFiles("types/Types.csproj");
        // This unrelated project is repaired by the PR. It must build at the head, but supplies
        // no baseline finding and must not prevent comparison of the actual predecessor.
        files["app/App.csproj"] = PathPolicyRepository.ClassLibraryProject().Replace("</Project>", """
            <Target Name="Unrelated" BeforeTargets="CoreCompile"><Error Text="Unused baseline project" /></Target>
            </Project>
            """, StringComparison.Ordinal);
        files["types/Types.csproj"] = PathPolicyRepository.ClassLibraryProject();
        files["types/packages.lock.json"] = EmptyPackageLock;
        files["types/Values.cs"] = """public static class Values { public const string Child = "legacy"; }""";
        files["consumer/Consumer.csproj"] = PathPolicyRepository.ClassLibraryProject().Replace("</Project>", """
            <ItemGroup><ProjectReference Include="../types/Types.csproj" /></ItemGroup>
            </Project>
            """, StringComparison.Ordinal);
        files["consumer/packages.lock.json"] = """
            {"version":1,"dependencies":{"net10.0":{"types":{"type":"Project"}}}}
            """;
        files["consumer/Paths.cs"] = """
            public static class Paths { public static string Read(string root) => Path.Combine(root, Values.Child); }
            """;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.CreateBranchAsync("repair", new Dictionary<string, string>
        {
            ["app/App.csproj"] = PathPolicyRepository.ClassLibraryProject(),
        });
        await repository.RestoreSolutionLockedAsync();

        var result = await repository.RunBuildSolutionAsync("main");

        AssertExitCode(result, 0);
        Assert.Contains($"base Release: merge-base solution filter selected {(inSolution ? 1 : 0)} project roots",
            result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("base Release: scanning 1 compiler contexts, 1 distinct files", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_ReleaseSelfComparisonChecksTheHeadOnceAndPairsExistingFindings()
    {
        var files = SolutionFixtureFiles();
        files["app/Existing.cs"] = PathPolicyRepository.LegacyProductionSource;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.RestoreSolutionLockedAsync();

        var result = await repository.RunBuildSolutionAsync("HEAD");

        AssertExitCode(result, 0);
        Assert.Contains("head Release: scanning 1 compiler contexts, 1 distinct files", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("comparison completed with 0 violations", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("materializing base snapshot", result.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PathPolicyRules.cs", true)]
    [InlineData("PathPolicyRules.md", false)]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_VerifierSourceChangeRechecksUnchangedProjects(string fileName, bool expectScan)
    {
        var files = SolutionFixtureFiles();
        files["app/Existing.cs"] = PathPolicyRepository.LegacyProductionSource;
        const string project = "tools/ForgeTrust.AppSurface.Evidence.Validation/";
        files[project + "Verifier.csproj"] = PathPolicyRepository.ClassLibraryProject();
        files[project + fileName] = "// Before";
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.CreateBranchAsync("rules", new Dictionary<string, string> { [project + fileName] = "// After" });

        using var console = new CliFx.Infrastructure.FakeInMemoryConsole();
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
    [Trait("TestHost", "path-policy-b")]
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
    [Trait("TestHost", "path-policy-b")]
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
    [Trait("TestHost", "path-policy-b")]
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
    [Trait("TestHost", "path-policy-b")]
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
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_BuildSolutionKeepsGeneratedDebugDocumentsUnderTheOwningProject()
    {
        var files = SolutionFixtureFiles();
        files["app/Patterns.cs"] = """
            using System.Text.RegularExpressions;
            public static partial class Patterns
            {
                [GeneratedRegex("abc")]
                public static partial Regex MatchAbc();
            }
            """;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.RestoreSolutionLockedAsync();

        var result = await repository.RunBuildSolutionAsync("HEAD");

        AssertExitCode(result, 0);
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
    [Trait("TestHost", "path-policy-b")]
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
    [Trait("TestHost", "path-policy-b")]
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
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_BuildSolutionMatchesOneExceptionAcrossCheckoutAndCommittedLineEndings()
    {
        const string path = "src/ExistingPaths.cs";
        var source = PathPolicyRepository.LegacyProductionSource.ReplaceLineEndings("\n");
        var call = Assert.Single(CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>());
        var files = SolutionFixtureFiles();
        files[".gitattributes"] = "*.cs text eol=crlf\n";
        files[path] = source.ReplaceLineEndings("\r\n");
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
        Assert.Contains("scanning 2 compiler contexts, 1 distinct files", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_RejectsRetiredPathPolicyOptions()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();
        string[][] retiredOptions =
        [
            ["--phase", "plan"],
            ["--shard", "projects-Release"],
            ["--reports", "unused"],
        ];

        foreach (var options in retiredOptions)
        {
            var result = await repository.RunExecutableAsync(repository.OperationArguments(["--base", "main", .. options]));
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
        await using var repository = await PathPolicyRepository.CreateAsync();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var cancellationExitCode = await Program.RunAsync(
            repository.OperationArguments("--base", "main"),
            cancelled.Token);

        Assert.Equal(130, cancellationExitCode);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_ReportsReleaseOnlyPathsAndPairsUnchangedOccurrences()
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
        await repository.CreateBranchAsync("release-only-path-policy", new Dictionary<string, string>(StringComparer.Ordinal)
        {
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

        var diagnostic = AssertSinglePathPolicyDiagnostic(result);
        Assert.StartsWith("Path policy: src/ReleaseOnlyNewPaths.cs:", diagnostic, StringComparison.Ordinal);
        Assert.Contains("HandBuiltPath.Interpolation", diagnostic, StringComparison.Ordinal);
        Assert.Contains("Filesystem path argument at line", diagnostic, StringComparison.Ordinal);
        Assert.Contains("Owner: src/ForgeTrust.Production.csproj|", diagnostic, StringComparison.Ordinal);
        Assert.Contains("|Release", diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain("|Debug", diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(existingPath, result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_HelpDocumentsThePathPolicyEntryPointAndExitCodes()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();

        var help = await repository.RunExecutableAsync(["path-policy", "--help"]);

        AssertExitCode(help, 0);
        Assert.Contains("path-policy --repository <value>", help.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("--event-file", help.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("--build-solution", help.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Exits 0 pass, 1 violation, 2 check error, 130 cancelled.", help.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_PassesWhenTheCommittedHeadIsItsOwnBase()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();

        var result = await repository.RunLocalAsync(repository.BaseCommit);

        AssertExitCode(result, 0);
        Assert.Contains("no affected source or exception entries", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-b")]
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
    [Trait("TestHost", "path-policy-b")]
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
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_ExceptionForShiftedOccurrenceDoesNotCoverItsCopy()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();
        var sourceRoot = CSharpSyntaxTree.ParseText(PathPolicyRepository.LegacyProductionSource).GetRoot();
        var source = Assert.Single(sourceRoot.DescendantNodes().OfType<InvocationExpressionSyntax>());
        var key = PathPolicyExceptions.Key("DynamicUnderBasePath", "src/ExistingPaths.cs", source);
        var candidate = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/ExistingPaths.cs"] = "// shifted legacy occurrence\n" + PathPolicyRepository.LegacyProductionSource.ReplaceLineEndings("\n").Replace(
                "        return existing;\n    }\n}",
                "        return existing;\n    }\n\n    public static string Copied(string root, string child) => Path.Combine(root, child);\n}",
                StringComparison.Ordinal),
            ["tests/ForgeTrust.AppSurface.Testing/path-policy-allowlist.yml"] = PathPolicyRepository.Allowlist(key),
        };

        await repository.CreateBranchAsync("copied-exception", candidate);
        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 1);
        Assert.Contains("src/ExistingPaths.cs:14:", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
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

    [Fact]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_PairsAnIdenticalLegacyOccurrenceWhenItsSiblingIsInserted()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();
        var source = PathPolicyRepository.LegacyProductionSource.ReplaceLineEndings("\n").Replace(
            "return existing;",
            "_ = Path.Combine(root, child);\nreturn existing + string.Empty;",
            StringComparison.Ordinal);
        Assert.NotEqual(PathPolicyRepository.LegacyProductionSource, source);

        await repository.CreateBranchAsync("identical-legacy-sibling", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/ExistingPaths.cs"] = source,
        });
        var result = await repository.RunPullRequestAsync();

        var finding = AssertSinglePathPolicyDiagnostic(result);
        Assert.Contains("src/ExistingPaths.cs:", finding, StringComparison.Ordinal);
        Assert.Contains("Owner: src/ForgeTrust.Production.csproj", finding, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_PreservesALegacyOccurrenceWhenItsStatementIsMutated()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();
        var source = PathPolicyRepository.LegacyProductionSource.ReplaceLineEndings("\n").Replace(
            "existing",
            "normalized",
            StringComparison.Ordinal);
        Assert.NotEqual(PathPolicyRepository.LegacyProductionSource, source);

        await repository.CreateBranchAsync("mutated-legacy-occurrence", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/ExistingPaths.cs"] = source,
        });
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
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_RejectsAnIdenticalLegacyOccurrenceMovedToAnotherBranch()
    {
        const string path = "src/MovedPath.cs";
        const string source = """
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
            """;
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles:
            new Dictionary<string, string>(StringComparer.Ordinal) { [path] = source });
        var moved = source.Replace("return Path.Combine(root, child);", "return __MOVED__;", StringComparison.Ordinal)
            .Replace("return child;", "return Path.Combine(root, child);", StringComparison.Ordinal)
            .Replace("return __MOVED__;", "return child;", StringComparison.Ordinal);
        await repository.CreateBranchAsync("move-call-to-else", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [path] = moved,
        });

        var result = await repository.RunLocalAsync("main");

        AssertExitCode(result, 1);
        Assert.Contains(path + ":13:", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_PairsLegacyOccurrencesAcrossControlSitesAndSourceSinkLineShifts()
    {
        const string path = "src/ControlSitePaths.cs";
        const string source = """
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
            """;
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles:
            new Dictionary<string, string>(StringComparer.Ordinal) { [path] = source });

        var shifted = "// harmless line shift\n" + source.ReplaceLineEndings("\n").Replace(
            "var path = $\"{root}/{child}\";",
            "var path = $\"{root}/{child}\"; // tokens unchanged",
            StringComparison.Ordinal);
        await repository.CreateBranchAsync("shifted-control-sites", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [path] = shifted,
        });

        var unchanged = await repository.RunLocalAsync("main");

        AssertExitCode(unchanged, 0);
        Assert.Contains("C# path policy passed.", unchanged.StandardOutput, StringComparison.Ordinal);

        var moved = source.ReplaceLineEndings("\n").Replace(
            "if (flag) { return Path.Combine(root, child); }\n        return child;",
            "if (flag) { return child; }\n        return Path.Combine(root, child);",
            StringComparison.Ordinal);
        Assert.NotEqual(source, moved);
        await repository.CreateBranchAsync("moved-control-site", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [path] = moved,
        });

        var newOccurrence = await repository.RunLocalAsync("main");

        AssertExitCode(newOccurrence, 1);
        Assert.Contains(path + ":", newOccurrence.StandardError, StringComparison.Ordinal);
        Assert.Contains("Path.Combine", newOccurrence.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_AnExceptionDoesNotFollowACallToAnotherBranch()
    {
        const string path = "src/BranchApproval.cs";
        var source = """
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
        var call = Assert.Single(CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>());
        var key = PathPolicyExceptions.Key("Path.Join", path, call);
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles: new Dictionary<string, string>
        {
            [path] = source,
            [PathPolicyExceptions.RepositoryPath] = $"""
                entries:
                  - key: {key}
                    category: Path.Join
                    path: {path}
                    reason: Approved only in the original branch.
                """
        });

        await repository.CreateBranchAsync("same-site", new Dictionary<string, string> { [path] = "// Shifted\n" + source });
        AssertExitCode(await repository.RunPullRequestAsync(), 0);

        var moved = source.Replace("if (flag) { return Path.Join(root, child); }\n        else { return child; }",
            "if (flag) { return child; }\n        else { return Path.Join(root, child); }", StringComparison.Ordinal);
        Assert.NotEqual(source, moved);
        await repository.CreateBranchAsync("different-site", new Dictionary<string, string> { [path] = moved });
        var result = await repository.RunPullRequestAsync();
        AssertExitCode(result, 2);
        Assert.Contains("is stale", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_PairsParenthesizedGuardsAndDistinguishesSwitchArmGuards()
    {
        const string path = "src/GuardedPaths.cs";
        var source = """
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
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles: new Dictionary<string, string> { [path] = source });
        await repository.CreateBranchAsync("parenthesized-guard", new Dictionary<string, string>
        {
            [path] = source.Replace("if (flag)", "if ((flag))", StringComparison.Ordinal)
        });
        AssertExitCode(await repository.RunPullRequestAsync(), 0);

        var moved = source.Replace("0 when flag => Path.Combine(root, child),\n            0 => child,",
            "0 when flag => child,\n            0 => Path.Combine(root, child),", StringComparison.Ordinal);
        Assert.NotEqual(source, moved);
        await repository.CreateBranchAsync("different-switch-arm", new Dictionary<string, string> { [path] = moved });
        var result = await repository.RunPullRequestAsync();
        AssertExitCode(result, 1);
        Assert.Contains("Path.Combine", result.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_PairsShiftedCallsWithRoslynLineBreaksAndBomMarkedSources(bool utf16)
    {
        const string path = "src/EncodedPaths.cs";
        var source = """
            using System.IO;
            internal static class EncodedPaths
            {
                internal static string Read(string root, string child) => Path.Join(root, child);
            }
            """.ReplaceLineEndings("\r");
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles: new Dictionary<string, string> { [path] = source });
        var encoding = utf16 ? Encoding.Unicode : null;
        await repository.CreateBranchAsync("shifted", new Dictionary<string, string>
        {
            [path] = "// Shifted\r" + source
        }, encoding);
        AssertExitCode(await repository.RunPullRequestAsync(), 0);

        await repository.CreateBranchAsync("changed", new Dictionary<string, string>
        {
            [path] = source.Replace("root, child", "root, \"updated.txt\"", StringComparison.Ordinal)
        }, encoding);
        AssertExitCode(await repository.RunPullRequestAsync(), 1);
    }

    [Fact]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_PairsRepeatedLegacyCallsByTheirStatementsWhenTheDiffChangesBothLines()
    {
        const string path = "src/RepeatedPaths.cs";
        const string source = """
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
            """;
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles:
            new Dictionary<string, string>(StringComparer.Ordinal) { [path] = source });
        var updated = source.ReplaceLineEndings("\n").Replace(
            "var first = Path.Combine(root, child);\n        var second = Path.Combine(root, child);",
            "var first = Path.Combine (root, child); var second = Path.Combine (root, child);",
            StringComparison.Ordinal);
        Assert.NotEqual(source, updated);
        await repository.CreateBranchAsync("repeated-legacy-reflow", new Dictionary<string, string>(StringComparer.Ordinal) { [path] = updated });

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 0);
        Assert.Contains("C# path policy passed.", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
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
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_AnExceptionNamesTheBoundFilesystemUse()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();
        const string path = "src/PlatformPath.cs";
        const string source = """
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
            [path] = source,
        });
        var reported = await repository.RunLocalAsync("main");
        AssertExitCode(reported, 1);
        var message = Assert.Single(reported.StandardError.Split('\n'), line =>
            line.Contains("use key path-policy-v1:", StringComparison.Ordinal));
        var key = message.Split(' ', StringSplitOptions.RemoveEmptyEntries).Single(word =>
            word.StartsWith("path-policy-v1:", StringComparison.Ordinal));
        var allowlist = $$"""
            entries:
              - key: {{key}}
                category: HandBuiltPath.Interpolation
                path: {{path}}
                reason: Platform-specific input for the reviewed file lookup
            """;
        await repository.CreateBranchAsync("sink-approval", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [path] = "// Harmless line shift\n" + source,
            [PathPolicyExceptions.RepositoryPath] = allowlist,
        });
        AssertExitCode(await repository.RunLocalAsync("main"), 0);

        await repository.CreateBranchAsync("sink-changed", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [path] = source.Replace("File.Exists", "Directory.Exists", StringComparison.Ordinal),
            [PathPolicyExceptions.RepositoryPath] = allowlist,
        });
        var changed = await repository.RunLocalAsync("main");

        AssertExitCode(changed, 2);
        Assert.Contains($"exception '{key}' is stale", changed.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_AnExceptionApprovesOnlyItsBindingAcrossLinkedContexts()
    {
        const string path = "shared/BoundSink.cs";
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
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="../shared/BoundSink.cs" /></ItemGroup>
            </Project>
            """;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [path] = "internal static class BoundSink { }",
                ["file-owner/FileOwner.csproj"] = project,
                ["directory-owner/DirectoryOwner.csproj"] = project.Replace(
                    "</PropertyGroup>", "<DefineConstants>USE_DIRECTORY</DefineConstants></PropertyGroup>", StringComparison.Ordinal),
            });
        await repository.CreateBranchAsync("linked-sink-diagnostics", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [path] = source,
        });
        var reported = await repository.RunLocalAsync("main");
        AssertExitCode(reported, 1);
        var diagnosticLines = reported.StandardError.Split('\n');
        var fileOwner = Array.FindIndex(diagnosticLines, line => line.Contains("Owner: file-owner/FileOwner.csproj", StringComparison.Ordinal));
        Assert.True(fileOwner >= 0, reported.StandardError);
        var key = diagnosticLines[fileOwner + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Single(word => word.StartsWith("path-policy-v1:", StringComparison.Ordinal));
        var allowlist = $$"""
            entries:
              - key: {{key}}
                category: HandBuiltPath.Interpolation
                path: {{path}}
                reason: Fixture approves the file lookup binding.
            """;
        await repository.CreateBranchAsync("linked-sink-file-approval", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [path] = source,
            [PathPolicyExceptions.RepositoryPath] = allowlist,
        });

        var result = await repository.RunLocalAsync("main");

        AssertExitCode(result, 1);
        Assert.Contains("Owner: directory-owner/DirectoryOwner.csproj", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("Owner: file-owner/FileOwner.csproj", result.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_SelectsGuidanceForProductionAndTestOwnersOfALinkedSource(bool sharedBinding)
    {
        const string path = "shared/LinkedGuidance.cs";
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup><Compile Include="../shared/LinkedGuidance.cs" /></ItemGroup>
            </Project>
            """;
        var testProject = project.Replace("</PropertyGroup>", "<IsTestProject>true</IsTestProject></PropertyGroup>",
            StringComparison.Ordinal);
        if (!sharedBinding)
            testProject = testProject.Replace("</PropertyGroup>", "<DefineConstants>USE_DIRECTORY</DefineConstants></PropertyGroup>",
                StringComparison.Ordinal);

        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [path] = "internal static class LinkedGuidance { }",
                ["z-production/Linked.Production.csproj"] = project,
                ["a-test/Linked.Tests.csproj"] = testProject,
            });
        await repository.CreateBranchAsync("linked-helper-guidance", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [path] = """
                #if USE_DIRECTORY
                using Filesystem = System.IO.Directory;
                #else
                using Filesystem = System.IO.File;
                #endif

                internal static class LinkedGuidance
                {
                    internal static bool Check()
                    {
                        var root = "fixtures";
                        return Filesystem.Exists($"{root}/file.txt");
                    }
                }
                """,
        });

        var result = await repository.RunLocalAsync("main");

        AssertExitCode(result, 1);
        var diagnosticLines = result.StandardError.Split('\n');
        var expectedDiagnosticCount = sharedBinding ? 1 : 2;
        Assert.Equal(expectedDiagnosticCount,
            diagnosticLines.Count(line => line.StartsWith($"Path policy: {path}:", StringComparison.Ordinal)));
        Assert.Equal(expectedDiagnosticCount,
            diagnosticLines.Count(line => line.StartsWith("  For an intentional platform exception, use key path-policy-v1:", StringComparison.Ordinal)));
        var production = Assert.Single(diagnosticLines,
            line => line.Contains("Owner: z-production/Linked.Production.csproj|", StringComparison.Ordinal));
        Assert.Contains("Use PathUtils.PathUnder, preserving the root and every child segment (root, file.txt).",
            production, StringComparison.Ordinal);
        var testOwner = Assert.Single(diagnosticLines,
            line => line.Contains("Owner: a-test/Linked.Tests.csproj|", StringComparison.Ordinal));
        Assert.Contains("Use TestPathUtils.RelativePath, preserving every relative segment (root, file.txt).",
            testOwner, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_RetainsOccurrenceOwnershipAcrossASourceRename()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();

        await repository.RenameFileBranchAsync("renamed-owned-source", "src/ExistingPaths.cs", "src/RenamedPaths.cs");
        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 0);
        Assert.Contains("C# path policy passed.", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_RetainsOccurrenceOwnershipAcrossAProjectRename()
    {
        await using var repository = await PathPolicyRepository.CreateAsync();
        await repository.RenameFileBranchAsync("renamed-project", "src/ForgeTrust.Production.csproj", "src/RenamedProduction.csproj");

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 0);
        Assert.Contains("C# path policy passed.", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_UsesCompilerOwnershipForBroadChangesAndNewlyLinkedSources()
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
            ["unowned/NewlyLinkedPaths.cs"] = PathPolicyRepository.NewlyLinkedSource,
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

        await repository.CreateBranchAsync("new-project-owner", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/ForgeTrust.Production.csproj"] = PathPolicyRepository.ClassLibraryProject(
                linkedSources: ["../shared/LinkedPaths.cs", "../unowned/NewlyLinkedPaths.cs"]),
        });
        var newlyLinked = await repository.RunPullRequestAsync();
        AssertExitCode(newlyLinked, 1);
        Assert.Contains("unowned/NewlyLinkedPaths.cs:", newlyLinked.Output, StringComparison.Ordinal);
        Assert.Contains("Owner: src/ForgeTrust.Production.csproj", newlyLinked.Output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_ProjectChangeReportsANewViolationInALinkedSourceWithAnException()
    {
        const string path = "shared/LinkedWithException.cs";
        const string owner = "owner/LinkedOwner.csproj";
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
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="../shared/LinkedWithException.cs" /></ItemGroup>
            </Project>
            """;
        var approvedCall = CSharpSyntaxTree.ParseText(source).GetRoot()
            .DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        var key = PathPolicyExceptions.Key("Path.Join", path, approvedCall);
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [path] = source,
                [owner] = project,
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
            [owner] = project.Replace("</PropertyGroup>", "<DefineConstants>ADD_FIXTURE</DefineConstants></PropertyGroup>",
                StringComparison.Ordinal),
        });

        var result = await repository.RunPullRequestAsync();

        var diagnostic = AssertSinglePathPolicyDiagnostic(result);
        Assert.Contains($"{path}:7:", diagnostic, StringComparison.Ordinal);
        Assert.Contains("newly-bound.txt", diagnostic, StringComparison.Ordinal);
        Assert.Contains($"Owner: {owner}|", diagnostic, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("owner/Directory.Build.props", false)]
    [InlineData("owner/Directory.Build.targets", false)]
    [InlineData("owner/Directory.Build.props", true)]
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_DirectoryBuildInputChangeReportsANewViolationInALinkedSource(string buildInput, bool fileBased)
    {
        const string path = "shared/LinkedBuildInput.cs";
        const string source = """
            using System.IO;

            internal static class LinkedBuildInput
            {
                internal static string Existing() => Path.Join("fixtures", "legacy.txt");
            #if ADD_FIXTURE
                internal static string NewlyBound() => Path.Join("fixtures", "newly-bound.txt");
            #endif
            }
            """;
        var owner = fileBased ? "owner/nested/Entry.cs" : "owner/nested/LinkedOwner.csproj";
        var ownerSource = fileBased ? """
            #:property TargetFramework=net10.0
            #:include ../../shared/LinkedBuildInput.cs
            System.Console.WriteLine("fixture");
            """ : """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="../../shared/LinkedBuildInput.cs" /></ItemGroup>
            </Project>
            """;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [path] = source,
                [owner] = ownerSource,
                [buildInput] = "<Project />",
            });
        await repository.CreateBranchAsync("scoped-build-input-enables-linked-call", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [buildInput] = """
                <Project>
                  <PropertyGroup><DefineConstants>$(DefineConstants);ADD_FIXTURE</DefineConstants></PropertyGroup>
                </Project>
                """,
        });

        var result = await repository.RunPullRequestAsync();

        var diagnostic = AssertSinglePathPolicyDiagnostic(result);
        Assert.Contains($"{path}:7:", diagnostic, StringComparison.Ordinal);
        Assert.Contains("newly-bound.txt", diagnostic, StringComparison.Ordinal);
        Assert.Contains($"Owner: {owner}|", diagnostic, StringComparison.Ordinal);
    }

    private const string ResponseSymbol = "PATH_POLICY_RESPONSE_FILE";
    private const string EnabledResponse = "-p:DefineConstants=" + ResponseSymbol;
    private const string DisabledResponse = "-p:DefineConstants=BASELINE_FLAG";

    /// <summary>The Git operation applied to the last file in a response-file chain.</summary>
    public enum ResponseFileEdit
    {
        /// <summary>Add or replace the file with a response that defines the test symbol.</summary>
        Write,
        /// <summary>Remove the tracked response file.</summary>
        Delete,
        /// <summary>Move the tracked response file out of automatic discovery.</summary>
        Rename,
    }

    /// <summary>Each row specifies the edit, original contents (null for an absent file) and paths from entry to edited file.</summary>
    public static TheoryData<ResponseFileEdit, string?, string[]> ResponseFileChanges => new()
    {
        { ResponseFileEdit.Write, null, ["owner/Directory.Build.rsp"] },
        { ResponseFileEdit.Write, DisabledResponse, ["owner/Directory.Build.rsp"] },
        { ResponseFileEdit.Delete, EnabledResponse, ["owner/Directory.Build.rsp"] },
        { ResponseFileEdit.Rename, EnabledResponse, ["owner/Directory.Build.rsp"] },
        { ResponseFileEdit.Write, null, ["owner/nested/MSBuild.rsp"] },
        { ResponseFileEdit.Write, DisabledResponse, ["owner/Directory.Build.rsp", "settings.rsp"] },
        { ResponseFileEdit.Write, DisabledResponse, ["owner/Directory.Build.rsp", "settings.args"] },
        { ResponseFileEdit.Write, DisabledResponse, ["owner/Directory.Build.rsp", "settings.rsp", "settings"] },
    };

    [Theory]
    [MemberData(nameof(ResponseFileChanges))]
    public async Task Operation_ReportsExistingPathCombineWhenOnlyResponseFileChanges(
        ResponseFileEdit edit, string? initialContents, string[] chain)
    {
        const string sourcePath = "shared/ResponseFilePaths.cs";
        const string ownerPath = "owner/nested/ResponseFileOwner.csproj";
        var responseFile = chain[^1];
        var condition = initialContents == EnabledResponse ? "!" + ResponseSymbol : ResponseSymbol;
        var source = $$"""
            using System.IO;

            internal static class ResponseFilePaths
            {
            #if {{condition}}
                internal static string Existing() => Path.Combine("fixtures", "active.txt");
            #endif
            }
            """;
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="../../shared/ResponseFilePaths.cs" Link="ResponseFilePaths.cs" /></ItemGroup>
            </Project>
            """;
        var baseFiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [sourcePath] = source,
            [ownerPath] = project,
        };
        for (var i = 1; i < chain.Length; i++)
            baseFiles[chain[i - 1]] = "@" + chain[i];
        if (initialContents is not null)
            baseFiles[responseFile] = initialContents;

        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(baseFiles);
        const string branch = "response-file-change";
        switch (edit)
        {
            case ResponseFileEdit.Write:
                await repository.CreateBranchAsync(branch, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [responseFile] = EnabledResponse,
                });
                break;
            case ResponseFileEdit.Delete:
                await repository.DeleteFileBranchAsync(branch, responseFile);
                break;
            case ResponseFileEdit.Rename:
                await repository.RenameFileBranchAsync(branch, responseFile, responseFile + ".disabled");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(edit));
        }

        var result = await repository.RunPullRequestAsync();

        var diagnostic = AssertSinglePathPolicyDiagnostic(result);
        Assert.Contains($"{sourcePath}:6:", diagnostic, StringComparison.Ordinal);
        Assert.Contains("Path.Combine", diagnostic, StringComparison.Ordinal);
        Assert.Contains($"Owner: {ownerPath}|", diagnostic, StringComparison.Ordinal);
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

    [Theory]
    [InlineData("docs/README.md", "Updated documentation.")]
    [InlineData("docs/.editorconfig", "root = true")]
    [InlineData("MSBuild.rsp", "-p:DefineConstants=ROOT_ONLY")]
    public async Task Operation_SkipsCompilationForChangesOutsideTheSourceScope(string input, string content)
    {
        // All fixture projects are below the root. Only Directory.Build.rsp applies recursively.
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles:
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["src/Directory.Build.rsp"] = "-p:DefineConstants=UNRELATED_RESPONSE",
            });
        await repository.CreateBranchAsync("unrelated-change", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [input] = content,
        });

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 0);
        Assert.Contains("no affected source or exception entries", result.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_RescansCallersWhenAPartialMemberStopsShadowingPath(
        bool changeCondition, bool useProperty, bool unconditional)
    {
        const string callerPath = "src/PartialCaller.cs";
        const string declarationPath = "src/PartialDeclaration.cs";
        const string caller = """
            using System.IO;
            internal static partial class PartialPaths
            {
                internal static string Read(string root, string child) => Path.Combine(root, child);
            }
            """;
        const string fieldDeclaration = """
            internal static partial class PartialPaths
            {
                #if ACTIVE_SHADOW
                private static readonly LocalPath Path = new();
                #endif
                private sealed class LocalPath
                {
                    internal string Combine(string root, string child) => child;
                }
            }
            """;
        var declaration = useProperty
            ? fieldDeclaration.Replace("readonly LocalPath Path =", "LocalPath Path { get; } =", StringComparison.Ordinal)
            : fieldDeclaration;
        if (unconditional)
            declaration = declaration.Replace("#if ACTIVE_SHADOW", "", StringComparison.Ordinal)
                .Replace("#endif", "", StringComparison.Ordinal);
        await using var repository = await PathPolicyRepository.CreateAsync(additionalBaseFiles: new Dictionary<string, string>
        {
            [callerPath] = caller,
            [declarationPath] = declaration,
            ["src/Directory.Build.props"] = """
                <Project>
                  <PropertyGroup><DefineConstants>ACTIVE_SHADOW</DefineConstants></PropertyGroup>
                </Project>
                """,
            ["unrelated/Unrelated.csproj"] = CompilerContextMustNotBuild,
            ["unrelated/PartialPaths.cs"] = "namespace Unrelated; internal static partial class PartialPaths { }"
        });
        await repository.CreateBranchAsync("remove-partial-shadow", new Dictionary<string, string>
        {
            [declarationPath] = changeCondition
                ? declaration.Replace("#if ACTIVE_SHADOW", "#if INACTIVE_SHADOW", StringComparison.Ordinal)
                : declaration.Replace("LocalPath Path", "LocalPath OtherPath", StringComparison.Ordinal)
        });

        var result = await repository.RunPullRequestAsync();
        AssertExitCode(result, 1);
        Assert.Contains(callerPath + ":", result.StandardError, StringComparison.Ordinal);
    }

    private const string OriginalCaller = """
        using System.IO;
        public class Caller : LibraryBase
        {
            public string Read(string root) => root;
        }
        """;

    private static string CallerWithCombine =>
        OriginalCaller.Replace("=> root;", "=> Path.Combine(root, \"child\");", StringComparison.Ordinal);

    private static string LibraryWithConditionalPath(string condition) => $$"""
        public class LibraryBase
        {
        #if {{condition}}
            protected static class Path
            {
                public static string Combine(string root, string child) => root;
            }
        #endif
        }
        """;

    private const string ChooseLibraryVariant = """
        <Target Name="ChooseLibraryVariant" BeforeTargets="AssignProjectConfiguration">
          <ItemGroup>
            <ProjectReference>
              <AdditionalProperties>ShadowPath=true</AdditionalProperties>
            </ProjectReference>
          </ItemGroup>
        </Target>
        """;

    /// <summary>Where the overriding consumer selects its version of the shared library.</summary>
    public enum ReferenceOverrideSource
    {
        /// <summary>Reference metadata present at project evaluation.</summary>
        Metadata,
        /// <summary>A target declared in the consumer project.</summary>
        LocalTarget,
        /// <summary>A target loaded through a project import.</summary>
        ImportedTarget,
        /// <summary>An import enabled by the assets file created during restore.</summary>
        RestoredImport,
    }

    [Theory]
    [InlineData(ReferenceOverrideSource.Metadata, "SHADOW", "Ordinary")]
    [InlineData(ReferenceOverrideSource.Metadata, "!SHADOW", "Override")]
    [InlineData(ReferenceOverrideSource.LocalTarget, "SHADOW", "Ordinary")]
    [InlineData(ReferenceOverrideSource.LocalTarget, "!SHADOW", "Override")]
    [InlineData(ReferenceOverrideSource.ImportedTarget, "SHADOW", "Ordinary")]
    [InlineData(ReferenceOverrideSource.ImportedTarget, "!SHADOW", "Override")]
    [InlineData(ReferenceOverrideSource.RestoredImport, "SHADOW", "Ordinary")]
    [InlineData(ReferenceOverrideSource.RestoredImport, "!SHADOW", "Override")]
    public async Task Operation_BindsEachCallerWithItsOwnReferenceProperties(
        ReferenceOverrideSource source, string shadowCondition, string expectedCaller)
    {
        static string ConsumerProject(string metadata = "", string targets = "") => $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Library/Library.csproj" {metadata} /></ItemGroup>
              {targets}
            </Project>
            """;

        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Library/Library.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <DefineConstants Condition="'$(ShadowPath)' == 'true'">$(DefineConstants);SHADOW</DefineConstants>
                  </PropertyGroup>
                </Project>
                """,
            ["Library/LibraryBase.cs"] = LibraryWithConditionalPath(shadowCondition),
            ["Override/Variant.targets"] = $"<Project>{ChooseLibraryVariant}</Project>",
            ["Ordinary/Ordinary.csproj"] = ConsumerProject(),
            ["Override/Override.csproj"] = source switch
            {
                ReferenceOverrideSource.Metadata => ConsumerProject(metadata: "AdditionalProperties=\"ShadowPath=true\""),
                ReferenceOverrideSource.LocalTarget => ConsumerProject(targets: ChooseLibraryVariant),
                ReferenceOverrideSource.ImportedTarget => ConsumerProject(targets: "<Import Project=\"Variant.targets\" />"),
                ReferenceOverrideSource.RestoredImport => ConsumerProject(targets: """
                    <Import Project="Variant.targets" Condition="Exists('$(BaseIntermediateOutputPath)project.assets.json')" />
                    """),
                _ => throw new ArgumentOutOfRangeException(nameof(source)),
            },
            ["Ordinary/Caller.cs"] = OriginalCaller,
            ["Override/Caller.cs"] = OriginalCaller,
        };
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(files);
        await repository.CreateBranchAsync("reference-properties", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Ordinary/Caller.cs"] = CallerWithCombine,
            ["Override/Caller.cs"] = CallerWithCombine,
        });
        var result = await repository.RunPullRequestAsync();

        var diagnostic = AssertSinglePathPolicyDiagnostic(result);
        // Only the two consumers and their library belong to this matrix. Even an
        // unselected nested project or script adds SDK work in every configuration.
        Assert.Contains("head Release: evaluating 3 projects", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("head Release: evaluating 0 file-based entries", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains($"{expectedCaller}/Caller.cs:", diagnostic, StringComparison.Ordinal);
        Assert.Contains("Path.Combine", diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain("|Debug", diagnostic, StringComparison.Ordinal);
        Assert.Contains($"{expectedCaller}/{expectedCaller}.csproj|net10.0|Release", diagnostic, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("EXPLICIT_FRAMEWORK", 1)]
    [InlineData("!EXPLICIT_FRAMEWORK", 0)]
    public async Task Operation_SelectingADependencyPreservesTheConsumersPathBinding(string shadowCondition, int expectedExit)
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
                ["library/LibraryBase.cs"] = LibraryWithConditionalPath(shadowCondition),
                [unrelated] = "public class Other { }",
                ["consumer/Consumer.csproj"] = """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                      <ItemGroup><ProjectReference Include="../library/Library.csproj" /></ItemGroup>
                    </Project>
                    """,
                [caller] = OriginalCaller,
            });

        var changes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [caller] = CallerWithCombine,
        };
        await repository.CreateBranchAsync("caller-only", changes);
        var alone = await repository.RunPullRequestAsync();
        AssertExitCode(alone, expectedExit);

        changes[unrelated] = "public class Other { public int Value => 1; }";
        await repository.CreateBranchAsync("caller-and-dependency", changes);
        var together = await repository.RunPullRequestAsync();
        AssertExitCode(together, expectedExit);
        Assert.Equal(alone.StandardError, together.StandardError);
    }

    [Fact]
    [Trait("TestHost", "path-policy-b")]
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
    [Trait("TestHost", "path-policy-b")]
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
    [Trait("TestHost", "path-policy-b")]
    public async Task Operation_RescansUnchangedReferencingProjectAfterProjectEdit()
    {
        const string callerPath = "client/ReferencedCaller.cs";
        const string declarationProject = "dependency/Dependency.csproj";
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <DefineConstants>INCLUDE_SHADOW</DefineConstants>
              </PropertyGroup>
            </Project>
            """;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(new Dictionary<string, string>
        {
            [declarationProject] = project,
            ["dependency/ConditionalDeclaration.cs"] = """
                namespace ReferencedBinding;
                public sealed class Anchor { }
                #if INCLUDE_SHADOW
                public static class Path
                {
                    public static string Combine(string root, string child) => child;
                }
                #endif
                """,
            ["client/Client.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../dependency/Dependency.csproj" /></ItemGroup>
                </Project>
                """,
            [callerPath] = """
                using System.IO;
                namespace ReferencedBinding;
                internal static class Caller
                {
                    internal static string Read(string root, string child) => Path.Combine(root, child);
                }
                """
        });
        await repository.CreateBranchAsync("remove-compiler-symbol", new Dictionary<string, string>
        {
            [declarationProject] = project.Replace("<DefineConstants>INCLUDE_SHADOW</DefineConstants>", "", StringComparison.Ordinal)
        });

        var result = await repository.RunPullRequestAsync();
        AssertExitCode(result, 1);
        Assert.Contains(callerPath + ":", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_RescansProjectWithAnExplicitExternalDirectoryBuildImport()
    {
        const string callerPath = "client/ImportedCaller.cs";
        const string imported = "config/Directory.Build.props";
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(new Dictionary<string, string>
        {
            [imported] = "<Project />",
            ["client/Client.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <Import Project="../config/Directory.Build.props" />
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """,
            [callerPath] = """
                using System.IO;
                internal static class ImportCaller
                {
                #if ADD_PATH
                    internal static string Read(string root, string child) => Path.Join(root, child);
                #endif
                }
                """
        });
        await repository.CreateBranchAsync("change-outside-import", new Dictionary<string, string>
        {
            [imported] = "<Project><PropertyGroup><DefineConstants>ADD_PATH</DefineConstants></PropertyGroup></Project>"
        });

        var result = await repository.RunPullRequestAsync();
        AssertExitCode(result, 1);
        Assert.Contains(callerPath + ":", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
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
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_RecognizesShebangFileBasedSourcesAsOwners()
    {
        const string path = "scripts/ShebangPaths.cs";
        const string original = """
            #!/usr/bin/env dotnet
            #:property TargetFramework=net10.0
            using System;

            Console.WriteLine("baseline file-based source");
            """;
        const string updated = """
            #!/usr/bin/env dotnet
            #:property TargetFramework=net10.0
            using System;
            using System.IO;

            var path = Path.Combine(args[0], args[1]);
            Console.WriteLine(path);
            """;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [path] = original });
        await repository.CreateBranchAsync("shebang-file-based-source", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [path] = updated,
        });

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 1);
        Assert.Contains(path + ":", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("Path.Combine", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-a")]
    public async Task Operation_ExpandsAFileBasedOwnerAfterALeadingBlockComment()
    {
        const string script = "scripts/CommentedEntry.cs";
        const string included = "scripts/lib/Included.cs";
        const string entry = """
            /* An authored title
               for the file-based entry point. */
            #:property TargetFramework=net10.0
            System.Console.WriteLine("entry point");
            """;
        await using var repository = await PathPolicyRepository.CreateFromFilesAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [script] = entry,
                [included] = """
                    using System.IO;
                    internal static class Included
                    {
                        internal static string Build(string root, string child) => Path.Combine(root, child);
                    }
                    """,
            });
        var updated = entry.Replace("System.Console", "#:include lib/Included.cs\nSystem.Console", StringComparison.Ordinal);
        await repository.CreateBranchAsync("commented-file-based-owner", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [script] = updated,
        });

        var result = await repository.RunPullRequestAsync();

        AssertExitCode(result, 1);
        Assert.Contains(included + ":", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("Owner: " + script, result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("TestHost", "path-policy-b")]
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
    [Trait("TestHost", "path-policy-a")]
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

        private PathPolicyRepository(string scratch, string root, string baseCommit)
        {
            _scratch = scratch;
            Root = root;
            BaseCommit = baseCommit;
        }

        internal string Root { get; }
        internal string BaseCommit { get; }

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

        internal static string FileBasedSource => """
            #:property TargetFramework=net10.0
            using System;

            Console.WriteLine("baseline file-based source");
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
        /// Exercises production, test, linked, nested and file-based sources in the same Git snapshot.
        /// </summary>
        internal static Task<PathPolicyRepository> CreateWithAllSourceKindsAsync()
        {
            var files = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["src/ForgeTrust.Production.csproj"] = ClassLibraryProject(linkedSources: ["../shared/LinkedPaths.cs"]),
                ["src/nested/ForgeTrust.Nested.csproj"] = ClassLibraryProject(
                    linkedSources: ["../../shared/LinkedPaths.cs", "../GlobalUsings.cs", "../ShadowedPath.cs"]),
                ["tests/ForgeTrust.Tests.csproj"] = ClassLibraryProject(isTestProject: true),
                ["src/ExistingPaths.cs"] = LegacyProductionSource,
                ["src/GlobalUsings.cs"] = GlobalUsingsSource,
                ["src/ShadowedPath.cs"] = ShadowedPathSource,
                ["tests/ExistingTestPaths.cs"] = LegacyTestSource,
                ["shared/LinkedPaths.cs"] = LegacyLinkedSource,
                ["src/nested/NestedPaths.cs"] = """
                    namespace Fixture.Nested;

                    public static class NestedPaths
                    {
                        public static string Existing(string root) => root;
                    }
                    """,
                ["scripts/FileBased.cs"] = FileBasedSource,
            };
            return CreateFromFilesAsync(files);
        }

        /// <summary>
        /// Commits only the supplied repository-relative files plus an empty allowlist if absent.
        /// Extra scripts require SDK evaluation on every scan. An unrelated nested project can
        /// force a second inventory and ordering restores even for otherwise independent callers.
        /// </summary>
        internal static async Task<PathPolicyRepository> CreateFromFilesAsync(IReadOnlyDictionary<string, string> files)
        {
            var scratch = Directory.CreateTempSubdirectory("appsurface-repository-path-policy-").FullName;
            var root = TestPathUtils.PathUnder(scratch, "repository");
            Directory.CreateDirectory(root);
            var fixture = new PathPolicyRepository(scratch, root, string.Empty);

            if (!files.ContainsKey("global.json"))
                await fixture.WriteAsync("global.json", TestSdkSelection.ReadRepositoryConfiguration());
            if (!files.ContainsKey(PathPolicyExceptions.RepositoryPath))
                await fixture.WriteAsync(PathPolicyExceptions.RepositoryPath, "entries: []\n");
            foreach (var (relativePath, content) in files)
                await fixture.WriteAsync(relativePath, content);

            await fixture.GitAsync("init", "--quiet", "--initial-branch=main");
            await fixture.GitAsync("add", "--all");
            await fixture.GitCommitAsync("base path-policy repository");
            var baseCommit = await fixture.GitAsync("rev-parse", "HEAD");

            return new PathPolicyRepository(scratch, root, baseCommit);
        }

        internal async Task CreateBranchAsync(string branch, IReadOnlyDictionary<string, string> files, Encoding? encoding = null)
        {
            await GitAsync("checkout", "--quiet", "-B", branch, "main");
            foreach (var (relativePath, content) in files)
                await WriteAsync(relativePath, content, encoding);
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

        internal Task<PathPolicyProcessResult> RunLocalAsync(string target) =>
            RunExecutableAsync(OperationArguments("--base", target));

        /// <summary>Runs the full tracked-source check using the optional solution build switch.</summary>
        internal async Task<PathPolicyProcessResult> RunBuildSolutionAsync(string target)
        {
            using var console = new CliFx.Infrastructure.FakeInMemoryConsole();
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

        internal async Task<PathPolicyProcessResult> RunPullRequestAsync()
        {
            var headCommit = await GitAsync("rev-parse", "HEAD");
            var eventPath = TestPathUtils.PathUnder(_scratch, "pull-request-event.json");
            var eventJson = JsonSerializer.Serialize(new
            {
                pull_request = new
                {
                    @base = new { sha = BaseCommit },
                    head = new { sha = headCommit },
                },
            });
            await File.WriteAllTextAsync(eventPath, eventJson);
            return await RunExecutableAsync(OperationArguments(
                "--event-file", eventPath,
                "--event-name", "pull_request"));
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

        private Task<string> GitCommitAsync(string message) => GitAsync(
            "-c", "user.name=AppSurface path policy tests",
            "-c", "user.email=appsurface-path-policy@example.invalid",
            "-c", "commit.gpgsign=false",
            "commit", "--quiet", "-m", message);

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
