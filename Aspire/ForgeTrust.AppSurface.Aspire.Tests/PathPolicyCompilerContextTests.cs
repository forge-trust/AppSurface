using System.Runtime.CompilerServices;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class PathPolicyCompilerContextTests
{
    private const string PathPolicyLogDirectoryName = "path-policy-logs";
    private const string MinimalSdkProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
        </Project>
        """;
    private const string ProjectWithLateSource = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
          <ItemGroup><Compile Remove="Late.cs" /></ItemGroup>
          <Target Name="AddLateCompileInput" BeforeTargets="CoreCompile">
            <ItemGroup><Compile Include="Late.cs" /></ItemGroup>
          </Target>
        </Project>
        """;

    [Fact]
    public void HistoricalBaseline_MatchesTheCheckedInCommit()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var file = TestPathUtils.PathUnder(repository, "tests", "config-key-compatibility", "baseline-commit.txt");

        Assert.Equal(File.ReadAllText(file).TrimEnd('\r', '\n'), PathPolicyFixtureFeed.ReadHistoricalCommit());
    }

    [Theory]
    [InlineData("tests/config-key-compatibility/candidate-bootstrap/CandidateBootstrap.csproj", "ConfigCandidate")]
    [InlineData("tests/config-key-compatibility/previous-consumer/PreviousConsumer.csproj", "ConfigHistorical")]
    [InlineData("tests/config-key-compatibility/previous-provider-plugin/PreviousProviderPlugin.csproj", "ConfigHistorical")]
    [InlineData("tests/fixtures/docs-concept-consumer/DocsConceptConsumer.csproj", "DocsCandidate")]
    [InlineData("tests/fixtures/docs-native-consumer/Bridge/DocsNativeBridge.csproj", "DocsCandidate")]
    [InlineData("tests/fixtures/docs-native-consumer/Direct/DocsNativeDirect.csproj", "DocsCandidate")]
    [InlineData("tests/fixtures/docs-native-consumer/Transitive/DocsNativeTransitive.csproj", "DocsCandidate")]
    [InlineData("tests/fixtures/docs-native-consumer/Unrelated.csproj", null)]
    public void GetPackageFamily_SelectsTheMatchingFixture(string path, string? family) =>
        Assert.Equal(family, PathPolicyFixtureFeed.GetPackageFamily(path)?.ToString());

    [Theory]
    [InlineData("<Project>", "failed to pack")]
    [InlineData("""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <IsPackable>false</IsPackable>
          </PropertyGroup>
        </Project>
        """, "did not produce")]
    public async Task ConfigFixtureFeed_RejectsFailedOrMissingSourceBuiltPackages(string project, string diagnostic)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", project);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyFixtureFeed.PrepareAsync(snapshot, compilerScratch, TestDotnetHost.ResolveExisting(),
                "Release", PathPolicyFixturePackages.ConfigCandidate, baseline: null, CancellationToken.None));

        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        Assert.Contains("ForgeTrust.AppSurface.Core", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_UsesOneSnapshotPackageFamilyForConfigCandidateFixture()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WritePackageProjects(snapshot, PathPolicyFixturePackages.ConfigCandidate);
        WriteFile(snapshot, "Config/ForgeTrust.AppSurface.Config/SnapshotConfig.cs", "public sealed class SnapshotConfig { }");
        const string fixture = "tests/config-key-compatibility/candidate-bootstrap/";
        WriteFile(snapshot, fixture + "CandidateBootstrap.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AppSurfaceConfigPackageVersion Condition="'$(AppSurfaceConfigPackageVersion)' == ''">99.0.0</AppSurfaceConfigPackageVersion>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="ForgeTrust.AppSurface.Core" Version="$(AppSurfaceCorePackageVersion)" />
                <PackageReference Include="ForgeTrust.AppSurface.Config" Version="$(AppSurfaceConfigPackageVersion)" />
                <PackageReference Include="ForgeTrust.AppSurface.Config.LocalSecrets" Version="$(AppSurfaceLocalSecretsPackageVersion)" />
                <PackageReference Include="ForgeTrust.AppSurface.Config.GoogleSecretManager" Version="$(AppSurfaceGooglePackageVersion)" />
              </ItemGroup>
            </Project>
            """);
        var source = fixture + "Fixture.cs";
        WriteFile(snapshot, source, "public sealed class Fixture { public SnapshotConfig Value { get; } = new(); }");

        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, [source],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Equal(fixture + "CandidateBootstrap.csproj", context.Owner.EntryPath);
        var config = Assert.IsAssignableFrom<Microsoft.CodeAnalysis.INamedTypeSymbol>(
            context.Model.Compilation.GetTypeByMetadataName("SnapshotConfig"));
        Assert.Equal("ForgeTrust.AppSurface.Config", config.ContainingAssembly.Name);
        Assert.False(File.Exists(TestPathUtils.PathUnder(snapshot, fixture.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Append("packages.lock.json").ToArray())));
    }

    [Theory]
    [InlineData(false, "requires repository history for the Config compatibility fixtures")]
    [InlineData(true, "Fetch the exact commit before running path policy")]
    public async Task LoadAsync_RejectsHistoricalConfigFixtureWithoutPinnedGitHistory(bool missingCommit, string diagnostic)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string fixture = "tests/config-key-compatibility/previous-consumer/";
        var source = fixture + "Fixture.cs";
        WriteFile(snapshot, fixture + "PreviousConsumer.csproj", MinimalSdkProject);
        WriteFile(snapshot, source, "public sealed class Fixture { }");

        PathPolicyConfigFixtureBaseline? baseline = null;
        if (missingCommit)
        {
            var repository = Directory.CreateDirectory(TestPathUtils.PathUnder(scratch.Root, "repository")).FullName;
            await RunGitAsync(repository, "init", "--quiet");
            baseline = new(repository, PathPolicyFixtureFeed.ReadHistoricalCommit());
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PathPolicyCompilation.LoadAsync(
            snapshot, [source], TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None,
            configBaseline: baseline));

        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        if (baseline is { } pinned)
            Assert.Contains(pinned.Commit, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_BindsPreviousConfigFixturesToTheHistoricalFamily()
    {
        using var scratch = new ScratchDirectory();
        var repository = TestPathUtils.PathUnder(scratch.Root, "repository");
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WritePackageProjects(repository, PathPolicyFixturePackages.ConfigHistorical);
        const string archivedSource = "Config/ForgeTrust.AppSurface.Config/PreviousConfig.cs";
        WriteFile(repository, archivedSource, """
            #if !HISTORICAL_FIXTURE
            #error The historical build overlay must be installed
            #endif
            public sealed class PreviousConfig { }
            """);
        WriteFile(repository, "Directory.Build.targets", "<Project />");

        await RunGitAsync(repository, "init", "--quiet");
        await RunGitAsync(repository, "add", "--", ".");
        await RunGitAsync(repository, "-c", "user.name=Path Policy Test", "-c", "user.email=test@example.invalid",
            "commit", "--quiet", "--no-gpg-sign", "-m", "Historical fixture input");
        var commit = await RunGitAsync(repository, "rev-parse", "HEAD");
        WriteFile(repository, archivedSource, "#error The working tree must not be used");
        const string fixtureRoot = "tests/config-key-compatibility/";
        WriteFile(snapshot, fixtureRoot + "old-build/Directory.Build.targets", """
            <Project>
              <PropertyGroup><DefineConstants>$(DefineConstants);HISTORICAL_FIXTURE</DefineConstants></PropertyGroup>
            </Project>
            """);
        var fixtures = new[]
        {
            (Directory: "previous-consumer/", Project: "PreviousConsumer"),
            (Directory: "previous-provider-plugin/", Project: "PreviousProviderPlugin"),
        };
        foreach (var fixture in fixtures)
        {
            var directory = fixtureRoot + fixture.Directory;
            WriteFile(snapshot, directory + fixture.Project + ".csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AppSurfacePackageVersion Condition="'$(AppSurfacePackageVersion)' == ''">99.0.0</AppSurfacePackageVersion>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="ForgeTrust.AppSurface.Config" Version="$(AppSurfacePackageVersion)" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, directory + "Fixture.cs",
                "public sealed class Fixture { public PreviousConfig Value { get; } = new(); }");
        }

        const string originalLock = "Existing compatibility lock";
        const string plugin = fixtureRoot + "previous-provider-plugin/";
        WriteFile(snapshot, plugin + "packages.lock.json", originalLock);
        var contexts = await PathPolicyCompilation.LoadAsync(snapshot,
            fixtures.Select(fixture => fixtureRoot + fixture.Directory + "Fixture.cs").ToArray(),
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None,
            configBaseline: new(repository, commit));

        Assert.Equal(fixtures.Select(fixture => fixtureRoot + fixture.Directory + fixture.Project + ".csproj"),
            contexts.Select(context => context.Owner.EntryPath));
        foreach (var context in contexts)
        {
            var config = Assert.IsAssignableFrom<Microsoft.CodeAnalysis.INamedTypeSymbol>(
                context.Model.Compilation.GetTypeByMetadataName("PreviousConfig"));
            Assert.Equal("ForgeTrust.AppSurface.Config", config.ContainingAssembly.Name);
        }
        Assert.Equal(originalLock, File.ReadAllText(TestPathUtils.PathUnder(snapshot,
            fixtureRoot.TrimEnd('/').Split('/').Concat(["previous-provider-plugin", "packages.lock.json"]).ToArray())));
    }

    [Fact]
    public async Task LoadAsync_ResolvesDocsConsumerPackagesThroughATransitiveProjectReference()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WritePackageProjects(snapshot, PathPolicyFixturePackages.DocsCandidate);
        WriteFile(snapshot, "Web/ForgeTrust.RazorWire/ForgeTrust.RazorWire.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="VerifyRazorWireGeneratedAssetsForPack" BeforeTargets="GenerateNuspec"
                      Condition="'$(VerifyRazorWireGeneratedAssetsBeforePack)' != 'false'">
                <Error Text="The compiler snapshot does not contain the browser build dependencies." />
              </Target>
            </Project>
            """);

        WriteFile(snapshot, "Web/ForgeTrust.AppSurface.Docs/DocsFixtureApi.cs", "public sealed class DocsFixtureApi { }");
        WriteFile(snapshot, "Directory.Packages.props", """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
            </Project>
            """);
        const string fixture = "tests/fixtures/docs-native-consumer/";
        WriteFile(snapshot, fixture + "Bridge/DocsNativeBridge.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="ForgeTrust.AppSurface.Docs" Version="[$(AppSurfacePackageVersion)]" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, fixture + "Transitive/DocsNativeTransitive.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Bridge/DocsNativeBridge.csproj" /></ItemGroup>
            </Project>
            """);
        const string consumer = fixture + "Transitive/Fixture.cs";
        WriteFile(snapshot, consumer, "public sealed class Fixture { public DocsFixtureApi Value { get; } = new(); }");

        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, [consumer],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Equal(fixture + "Transitive/DocsNativeTransitive.csproj", context.Owner.EntryPath);
        var api = Assert.IsAssignableFrom<Microsoft.CodeAnalysis.INamedTypeSymbol>(
            context.Model.Compilation.GetTypeByMetadataName("DocsFixtureApi"));
        Assert.Equal("ForgeTrust.AppSurface.Docs", api.ContainingAssembly.Name);
    }

    [Fact]
    public async Task LoadAsync_ResolvesTheStandaloneFileBasedConsolePackagePins()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Directory.Packages.props", """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
            </Project>
            """);
        const string source = "examples/file-based-console/Program.cs";
        WriteFile(snapshot, source, """
            #:property PublishAot=false
            #:package CliWrap@3.10.1
            System.Console.WriteLine(typeof(CliWrap.Cli).Name);
            """);

        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, [source],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Equal(source, context.Owner.EntryPath);
        var api = Assert.IsAssignableFrom<Microsoft.CodeAnalysis.INamedTypeSymbol>(
            context.Model.Compilation.GetTypeByMetadataName("CliWrap.Cli"));
        Assert.Equal("CliWrap", api.ContainingAssembly.Name);
    }

    private static void WritePackageProjects(string root, PathPolicyFixturePackages family)
    {
        foreach (var project in PathPolicyFixtureFeed.GetProjectsToPack(family))
            WriteFile(root, project, MinimalSdkProject);
    }

    private static async Task<string> RunGitAsync(string repository, params string[] arguments)
    {
        var result = await new EvidenceCommandRunner().RunAsync(
            new EvidenceCommandRequest("git", arguments, repository, TimeSpan.FromSeconds(30)));
        Assert.True(result.ExitCode == 0 && !result.OutputTruncated,
            $"git {string.Join(' ', arguments)} failed ({result.ExitCode}). " +
            $"stdout: {result.StandardOutput} stderr: {result.StandardError}");
        return result.StandardOutput.Trim();
    }

    [Theory]
    [InlineData("", "cannot be empty")]
    [InlineData("/", "normalized and repository-relative")]
    [InlineData("/src/Rooted.cs", "normalized and repository-relative")]
    [InlineData("src/./Nested.cs", "normalized and repository-relative")]
    [InlineData("../Outside.cs", "normalized and repository-relative")]
    [InlineData("src/NotCSharp.txt", "must be a C# file")]
    public async Task LoadAsync_RejectsInvalidSourcePathsBeforeSdkEvaluation(string sourcePath, string diagnostic)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = Directory.CreateDirectory(TestPathUtils.PathUnder(scratch.Root, "snapshot")).FullName;
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");

        var error = await Assert.ThrowsAsync<ArgumentException>(() => PathPolicyCompilation.LoadAsync(
            snapshot, [sourcePath], TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_DistinguishesAbsentAndUnownedSourcesDuringCompilerDiscovery()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Unowned.cs", "internal static class Unowned { }\n");
        WriteFile(snapshot, "Empty.cs", "// This file has no compiler directives.\n");
        WriteFile(snapshot, "BuildOnly/BuildOnly.csproj", "<Project />");
        foreach (var ignored in new[] { ".git", "bin", "obj", "node_modules", "artifacts", "TestResults" })
            WriteFile(snapshot, ignored + "/Generated.csproj", "This malformed project should not be evaluated.");
        var dotnet = TestDotnetHost.ResolveExisting();

        var absent = await Assert.ThrowsAsync<FileNotFoundException>(() => PathPolicyCompilation.LoadAsync(
            snapshot, ["Missing.cs"], dotnet, compilerScratch, CancellationToken.None));
        var unowned = await PathPolicyCompilation.LoadAsync(snapshot, ["Unowned.cs"], dotnet, compilerScratch,
            CancellationToken.None);

        Assert.Contains("absent from this snapshot: 'Missing.cs'", absent.Message, StringComparison.Ordinal);
        Assert.Empty(unowned);
    }

    [Fact]
    public async Task LoadAsync_RejectsAnAbsentSnapshotAndSkipsAnAbsentExpandedOwner()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        var dotnet = TestDotnetHost.ResolveExisting();
        var expanded = new[] { "Scripts/Removed.cs", "Projects/Removed.csproj" };

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, [], dotnet, compilerScratch, CancellationToken.None, expanded));
        Directory.CreateDirectory(snapshot);

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, [], dotnet, compilerScratch,
            CancellationToken.None, expanded);

        Assert.Empty(contexts);
    }

    [Fact]
    public async Task LoadAsync_DistinguishesSdkEvaluationFromCompileFailures()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        var dotnet = TestDotnetHost.ResolveExisting();
        const string project = "Project/Example.csproj";
        const string source = "Project/Example.cs";

        WriteFile(snapshot, project, "<Project>");
        WriteFile(snapshot, source, "public sealed class Example { MissingType Field = default!; }");
        var evaluationError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, [source], dotnet, compilerScratch, CancellationToken.None));
        Assert.Contains("MSBuild item evaluation failed for 'Project/Example.csproj'", evaluationError.Message, StringComparison.Ordinal);
        Assert.Contains("MSB", evaluationError.Message, StringComparison.Ordinal);

        WriteFile(snapshot, project, MinimalSdkProject);
        var compileError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, [source], dotnet, compilerScratch, CancellationToken.None));
        Assert.Contains("SDK compiler-context acquisition failed for 'Project/Example.csproj|net10.0|Release'", compileError.Message,
            StringComparison.Ordinal);
        Assert.Contains("MissingType", compileError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("#:property PublishAot=false", "File-based compiler-context acquisition", "UnknownVariable")]
    [InlineData("#:unsupported Fixture", "File-based SDK item evaluation", "unsupported")]
    public async Task LoadAsync_ReportsTheSdkStageThatRejectedAnExpandedFileBasedEntry(
        string directive, string stage, string diagnostic)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string script = "Scripts/Broken.cs";
        WriteFile(snapshot, script, $"""
            {directive}
            global::System.Console.WriteLine(UnknownVariable);
            """);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, [], TestDotnetHost.ResolveExisting(), compilerScratch,
                CancellationToken.None, expandOwners: [script]));

        Assert.Contains($"{stage} failed for 'Scripts/Broken.cs'", error.Message, StringComparison.Ordinal);
        Assert.Contains(diagnostic, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LoadAsync_RejectsBuildTargetsThatDoNotProduceCSharpCompilerArguments()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Project/Custom.csproj", """
            <Project>
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="Input.cs" /></ItemGroup>
              <Target Name="Restore" />
              <Target Name="Build" />
            </Project>
            """);
        WriteFile(snapshot, "Project/Input.cs", "public sealed class CustomInput { }");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, ["Project/Input.cs"], TestDotnetHost.ResolveExisting(),
                compilerScratch, CancellationToken.None));

        Assert.Contains("SDK returned no C# compiler arguments for 'Project/Custom.csproj|net10.0|Release'",
            error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<ItemGroup><CscCommandLineArgs Include='/nullable:invalid' /></ItemGroup>", "Roslyn could not parse SDK compiler arguments")]
    [InlineData("<ItemGroup><CscCommandLineArgs Include='/reference:Vanished.dll' /></ItemGroup>", "could not be resolved")]
    [InlineData("<Delete Files='Input.cs' />", "SDK compiler input is missing")]
    [InlineData("<PropertyGroup><CompilerGeneratedFilesOutputPath>obj/missing-generated</CompilerGeneratedFilesOutputPath></PropertyGroup>",
        "did not create the compiler-generated source directory")]
    public async Task LoadAsync_RejectsIncompleteOrInvalidCapturedCompilerInputs(string outputChange, string diagnostic)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Project/Inputs.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="AmendCompilerOutput" AfterTargets="Build">
                {outputChange}
              </Target>
            </Project>
            """);
        WriteFile(snapshot, "Project/Input.cs", "public sealed class CompilerInput { }");

        var error = await Record.ExceptionAsync(() =>
            PathPolicyCompilation.LoadAsync(snapshot, ["Project/Input.cs"], TestDotnetHost.ResolveExisting(),
                compilerScratch, CancellationToken.None));

        Assert.NotNull(error);
        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_UsesCapturedCompilerSourcesWhenPostBuildCompileItemsChange()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string source = "Project/Input.cs";
        WriteFile(snapshot, "Project/Inputs.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="ChangeCompileItemsAfterBuild" AfterTargets="Build">
                <ItemGroup>
                  <Compile Remove="Input.cs" />
                  <Compile Include="PostBuildOnly.cs" />
                </ItemGroup>
              </Target>
            </Project>
            """);
        WriteFile(snapshot, source, "public sealed class CompilerInput { }");

        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, [source],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Equal(source, context.Path);
        Assert.Equal("CompilerInput", GetDeclaredTypeName(context));
    }

    [Theory]
    [InlineData("Shared/LateSource.cs")]
    [InlineData("Shared/LateSource.CS")]
    public async Task LoadAsync_ExpandsCompileInputsAddedBeforeCoreCompile(string source)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string project = "Project/Inputs.csproj";
        WriteFile(snapshot, project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <Target Name="AddLateCompileInput" BeforeTargets="CoreCompile">
                <ItemGroup><Compile Include="../{source}" /></ItemGroup>
              </Target>
            </Project>
            """);
        WriteFile(snapshot, source, "public sealed class LateCompilerInput { }");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, [], TestDotnetHost.ResolveExisting(),
            compilerScratch, CancellationToken.None, expandOwners: [project]);

        var context = Assert.Single(contexts);
        Assert.Equal(source, context.Path);
        Assert.True(context.ExpandedOwner);
        Assert.Equal("LateCompilerInput", GetDeclaredTypeName(context));
    }

    [Fact]
    public async Task LoadAsync_FindsDirectSourceAddedBeforeCoreCompile()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string project = "Project/ZOwners.csproj";
        const string source = "Project/LateSource.cs";
        WriteFile(snapshot, "Project/AOther.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup><Compile Include="Anchor.cs" /></ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <Target Name="AddLateCompileInput" BeforeTargets="CoreCompile">
                <ItemGroup><Compile Include="LateSource.cs" /></ItemGroup>
              </Target>
            </Project>
            """);
        WriteFile(snapshot, source, "public sealed class LateCompilerInput { }");
        WriteFile(snapshot, "Project/Anchor.cs", "public sealed class OtherCompilerInput { }");

        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, [source],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Equal(source, context.Path);
        Assert.Equal(project, context.Owner.EntryPath);
        Assert.Equal("LateCompilerInput", GetDeclaredTypeName(context));
    }

    [Fact]
    public void ProjectGraph_TraversesBothDirectionsAcrossFrameworksAndCycles()
    {
        using var scratch = new ScratchDirectory();
        var app = TestPathUtils.PathUnder(scratch.Root, "App.csproj");
        var bridge = TestPathUtils.PathUnder(scratch.Root, "Bridge.csproj");
        var library = TestPathUtils.PathUnder(scratch.Root, "Library.csproj");
        var external = TestPathUtils.PathUnder(scratch.Root, "External.csproj");
        var graph = new PathPolicyProjectGraph([
            new(app, false, [
                new("net10.0", [], [bridge]),
                new("net9.0", [], [bridge, external]),
            ]),
            new(bridge, true, [new("net10.0", [], [library])]),
            new(library, true, [new("net10.0", [], [bridge])]),
        ]);

        // Only a path reached through a reference can disqualify an owner from being a batch root.
        var dependencies = graph.FindDependencies([app], CancellationToken.None);
        Assert.Equal([bridge, external, library], dependencies.Order(StringComparer.Ordinal));
        var cycle = graph.FindDependencies([bridge], CancellationToken.None);
        Assert.Equal([bridge, library], cycle.Order(StringComparer.Ordinal));

        var consumers = new HashSet<string>(PathPolicyProjectGraph.PathComparer) { library };
        graph.ExpandConsumers(consumers, CancellationToken.None);
        Assert.Equal([app, bridge, library], consumers.Order(StringComparer.Ordinal));
        Assert.False(graph.Projects.ContainsKey(external));
        var externalConsumers = new HashSet<string>(PathPolicyProjectGraph.PathComparer) { external };
        graph.ExpandConsumers(externalConsumers, CancellationToken.None);
        Assert.Equal([app, external], externalConsumers.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ProjectGraph_UsesPlatformPathIdentityAndHonorsCancellation()
    {
        using var scratch = new ScratchDirectory();
        var app = TestPathUtils.PathUnder(scratch.Root, "App.csproj");
        var alternateCase = TestPathUtils.PathUnder(scratch.Root, "app.csproj");
        var library = TestPathUtils.PathUnder(scratch.Root, "Library.csproj");
        var graph = new PathPolicyProjectGraph([new(app, true, [new("net10.0", [], [library])])]);

        Assert.Equal(OperatingSystem.IsWindows(), graph.Projects.ContainsKey(alternateCase));
        Assert.Equal(OperatingSystem.IsWindows(),
            graph.FindDependencies([alternateCase], CancellationToken.None).Contains(library));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => graph.FindDependencies([app], cancelled.Token));
        var consumers = new HashSet<string>(PathPolicyProjectGraph.PathComparer) { library };
        Assert.Throws<OperationCanceledException>(() => graph.ExpandConsumers(consumers, cancelled.Token));
        Assert.Equal(library, Assert.Single(consumers));
    }

    [Fact]
    public void ReconcileReferences_UsesPlatformPathIdentityAndKeepsInnerBuildsSeparate()
    {
        using var scratch = new ScratchDirectory();
        var direct = TestPathUtils.PathUnder(scratch.Root, "Direct.csproj");
        var alternateCase = TestPathUtils.PathUnder(scratch.Root, "direct.csproj");
        var dependency = TestPathUtils.PathUnder(scratch.Root, "Dependency.csproj");
        var context = new ProjectEvaluationContext("net10.0", [], [direct]);
        string[] initial = [direct, alternateCase, dependency];

        var single = context.ReconcileReferences(initial, singleTarget: true);
        var inner = context.ReconcileReferences(initial, singleTarget: false);

        string[] expected = OperatingSystem.IsWindows() ? [direct, dependency] : [direct, alternateCase, dependency];
        Assert.Equal(expected, single.ProjectReferences);
        Assert.Equal([direct], inner.ProjectReferences);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadAsync_ExpandsConsumersWithAReferenceVisibleOnlyDuringDiscovery(bool responseFile)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        const string project = "Library/Library.csproj";
        WriteFile(snapshot, project, MinimalSdkProject);
        WriteFile(snapshot, "Library/Library.cs", "public class Library { }");
        WriteFile(snapshot, "Consumer/Consumer.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <IncludeLibrary Condition="'$(TargetFramework)' == ''">true</IncludeLibrary>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup Condition="'$(IncludeLibrary)' == 'true'">
                <ProjectReference Include="../Library/Library.csproj" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "Consumer/Consumer.cs", "public class Consumer { }");
        if (responseFile)
            WriteFile(snapshot, "Consumer/Directory.Build.rsp", "-p:DefineConstants=FROM_RESPONSE");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, [], TestDotnetHost.ResolveExisting(),
            TestPathUtils.PathUnder(scratch.Root, "compiler"), CancellationToken.None, expandOwners: [project]);

        Assert.Equal(["Consumer", "Library"], contexts.Select(GetDeclaredTypeName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadAsync_BatchAndIndividualBuildsExposeTheSameFrameworkToEarlyImports(bool batch)
    {
        using var scratch = new ScratchDirectory();
        const string source = "First/Source.cs";
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Directory.Build.props", """
            <Project>
              <PropertyGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <DefineConstants>$(DefineConstants);FRAMEWORK_KNOWN</DefineConstants>
              </PropertyGroup>
            </Project>
            """);
        foreach (var name in new[] { "First", "Second" })
            WriteFile(snapshot, $"{name}/Owner.csproj", MinimalSdkProject);
        WriteFile(snapshot, source, """
            public class First
            {
            #if FRAMEWORK_KNOWN
                public string Build(string root) => System.IO.Path.Combine(root, "child");
            #endif
            }
            """);
        WriteFile(snapshot, "Second/Source.cs", "public class Second { }");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, batch ? [source, "Second/Source.cs"] : [source],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        var first = Assert.Single(contexts, context => context.Path == source);
        var finding = Assert.Single(PathPolicyRules.Scan(first.Model, CancellationToken.None));
        Assert.Equal("Path.Combine", finding.Rule);
        var stages = ReadPathPolicyStages(compilerScratch);
        Assert.Equal(batch ? 1 : 0, stages.Batches);
        Assert.Equal(batch ? 0 : 1, stages.Individual);
    }

    [Theory]
    [InlineData("'$(TargetFramework)' == 'net10.0'")]
    [InlineData("'$(TargetFramework)' == 'net10.0' and '$(ProvideCommandLineArgs)' == 'true' and '$(EmitCompilerGeneratedFiles)' == 'true'")]
    public async Task LoadAsync_PreservesFrameworkConditionalImportsAndExcludesReferencingProjectsFromBatches(string condition)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        foreach (var name in new[] { "Library", "Consumer", "Unrelated" })
            WriteFile(snapshot, $"{name}/{name}.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Library/Directory.Build.props", $"""
            <Project>
              <PropertyGroup Condition="{condition}">
                <CustomAfterMicrosoftCommonTargets>$(MSBuildThisFileDirectory)Extra.targets</CustomAfterMicrosoftCommonTargets>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Library/Extra.targets", """
            <Project>
              <PropertyGroup><DefineConstants>$(DefineConstants);CUSTOM_IMPORT</DefineConstants></PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Library/Source.cs", """
            public class Library
            {
            #if CUSTOM_IMPORT
                public string Build(string root) => System.IO.Path.Combine(root, "child");
            #endif
            }
            """);
        WriteFile(snapshot, "Consumer/Directory.Build.props", """
            <Project>
              <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <ProjectReference Include="../Library/Library.csproj" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "Consumer/Source.cs", "public class Consumer : Library { }");
        WriteFile(snapshot, "Unrelated/Source.cs", "public class Unrelated { }");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot,
            ["Library/Source.cs", "Consumer/Source.cs", "Unrelated/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        var library = Assert.Single(contexts, context => context.Path == "Library/Source.cs");
        var finding = Assert.Single(PathPolicyRules.Scan(library.Model, CancellationToken.None));
        Assert.Equal("Path.Combine", finding.Rule);
        Assert.Equal(["Consumer", "Library", "Unrelated"], contexts.Select(GetDeclaredTypeName));
        var stages = ReadPathPolicyStages(compilerScratch);
        Assert.Equal(0, stages.Batches);
        Assert.Equal(3, stages.Individual);
    }

    [Fact]
    public async Task LoadAsync_PreservesDriverResponsePropertiesAndExplicitBuildSettings()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        // Supply the same globals to both SDK drivers without writing to the machine's MSBuild.rsp.
        WriteFile(compilerScratch, "Directory.Build.rsp", "-p:IncludeLink=true -p:configuration=Debug");
        WriteFile(snapshot, "Library/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup Condition="'$(IncludeLink)' == 'true' and '$(Configuration)' == 'Release'">
                <Compile Include="../Shared/Linked.cs" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "Shared/Linked.cs", "public class Linked { }");
        WriteFile(snapshot, "Other/Other.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Other/Source.cs", "public class Other { }");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, ["Shared/Linked.cs", "Other/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(["Other", "Linked"], contexts.Select(GetDeclaredTypeName));
        Assert.Equal(1, ReadPathPolicyStages(compilerScratch).Batches);
    }

    [Theory]
    [InlineData("First/Directory.Build.rsp")]
    [InlineData("First/MSBuild.rsp")]
    public async Task LoadAsync_PreservesResponseFileSymbolsWhileOtherOwnersBatch(string responseFile)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string source = "First/Source.cs";
        WriteFile(snapshot, responseFile, "-p:DefineConstants=FROM_RESPONSE");
        foreach (var name in new[] { "First", "Second", "Third" })
            WriteFile(snapshot, $"{name}/{name}.csproj", MinimalSdkProject);
        WriteFile(snapshot, source, """
            public class First
            {
            #if FROM_RESPONSE
                public string Build(string root) => System.IO.Path.Combine(root, "child");
            #endif
            }
            """);
        WriteFile(snapshot, "Second/Source.cs", """
            #if FROM_RESPONSE
            #error The response file belongs to the other project.
            #endif
            public class Second { }
            """);
        WriteFile(snapshot, "Third/Source.cs", "public class Third { }");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, [source, "Second/Source.cs", "Third/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(["First", "Second", "Third"], contexts.Select(GetDeclaredTypeName));
        var finding = Assert.Single(PathPolicyRules.Scan(contexts[0].Model, CancellationToken.None));
        Assert.Equal("Path.Combine", finding.Rule);
        var stages = ReadPathPolicyStages(compilerScratch);
        Assert.Equal(1, stages.Batches);
        Assert.Equal(1, stages.Individual);
    }

    [Fact]
    public async Task LoadAsync_DiscoversLinkedSourcesAndDependenciesFromAnAncestorResponseFile()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Packages/Directory.Build.rsp", "-p:IncludeLink=true");
        WriteFile(snapshot, "Packages/Library/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup Condition="'$(IncludeLink)' == 'true'">
                <Compile Include="../../Shared/Linked.cs" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "Packages/Library/Library.cs", "public class Library { }");
        WriteFile(snapshot, "Shared/Linked.cs", "public class Linked { }");
        foreach (var name in new[] { "Consumer", "Other" })
        {
            WriteFile(snapshot, $"{name}/{name}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Packages/Library/Library.csproj" /></ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Source.cs", $"public class {name} : Library {{ }}");
        }

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot,
            ["Shared/Linked.cs", "Consumer/Source.cs", "Other/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(["Consumer", "Other", "Linked"], contexts.Select(GetDeclaredTypeName));
        var stages = ReadPathPolicyStages(compilerScratch);
        Assert.Equal(0, stages.Batches);
        Assert.Equal(3, stages.Individual);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadAsync_DiscoversEveryFrameworkSelectedByAnAncestorResponseFile(bool aboveSnapshot)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        WriteFile(aboveSnapshot ? scratch.Root : snapshot, "Directory.Build.rsp", "-p:MultiTarget=true");
        WriteFile(snapshot, "Library/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks Condition="'$(MultiTarget)' == 'true'">netstandard2.0;net10.0</TargetFrameworks>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Library/Source.cs", "public class Library { }");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, ["Library/Source.cs"],
            TestDotnetHost.ResolveExisting(), TestPathUtils.PathUnder(scratch.Root, "compiler"), CancellationToken.None);

        Assert.Equal(["net10.0", "netstandard2.0"], contexts.Select(context => context.Owner.TargetFramework));
    }

    [Fact]
    public async Task LoadAsync_ReportsTheOwnerWhenAResponseFileIncludeIsMissing()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        WriteFile(snapshot, "Library/Directory.Build.rsp", "@missing.rsp");
        WriteFile(snapshot, "Library/Library.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Library/Source.cs", "public class Library { }");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, ["Library/Source.cs"], TestDotnetHost.ResolveExisting(),
                TestPathUtils.PathUnder(scratch.Root, "compiler"), CancellationToken.None));

        Assert.Contains("MSBuild item evaluation failed for 'Library/Library.csproj'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadAsync_IsolatesCoLocatedProjectsAndTheirConsumers(bool throughReferences)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        var requested = new List<string>();
        foreach (var name in new[] { "First", "Second" })
        {
            WriteFile(snapshot, $"Shared/{name}.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                  </PropertyGroup>
                  <ItemGroup><Compile Include="{name}.cs" /></ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"Shared/{name}.cs", $"public class {name} {{ }}");
            if (throughReferences)
            {
                WriteFile(snapshot, $"{name}/Caller.csproj", $"""
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                      <ItemGroup><ProjectReference Include="../Shared/{name}.csproj" /></ItemGroup>
                    </Project>
                    """);
                WriteFile(snapshot, $"{name}/Source.cs", $"public class Caller : {name} {{ }}");
                requested.Add($"{name}/Source.cs");
            }
            else
                requested.Add($"Shared/{name}.cs");

            WriteFile(snapshot, $"Other{name}/Other.csproj", MinimalSdkProject);
            WriteFile(snapshot, $"Other{name}/Source.cs", "public class Other { }");
            requested.Add($"Other{name}/Source.cs");
        }

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, requested,
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(requested.Order(StringComparer.Ordinal), contexts.Select(context => context.Path));
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 2, ForcedCaptures: 0),
            ReadPathPolicyStages(compilerScratch));
    }

    [Fact]
    public async Task LoadAsync_IsolatesIntermediatePathsThatConvergeOnlyAfterRestore()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        foreach (var name in new[] { "First", "Second" })
        {
            WriteFile(snapshot, $"{name}/{name}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <IntermediateOutputPath Condition="Exists('$(BaseIntermediateOutputPath)project.assets.json')">../shared/</IntermediateOutputPath>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Source.cs", $"public class {name} {{ }}");
        }

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, ["First/Source.cs", "Second/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(["First", "Second"], contexts.Select(GetDeclaredTypeName));
        // Discovery admits both. The filter sees the redirected intermediate directory and builds neither.
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 2, ForcedCaptures: 0),
            ReadPathPolicyStages(compilerScratch));
    }

    [Fact]
    public async Task LoadAsync_KeepsDifferentFrameworksOutOfTheSameBatch()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Library/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Library/Source.cs", """
            #if !NETSTANDARD2_0
            #error A referencing project's framework must not override the library's framework.
            #endif
            public class Library { }
            """);
        foreach (var name in new[] { "First", "Second" })
        {
            WriteFile(snapshot, $"{name}/Owner.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Source.cs", $"public class {name} : Library {{ }}");
        }

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot,
            ["First/Source.cs", "Library/Source.cs", "Second/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(["net10.0", "netstandard2.0", "net10.0"], contexts.Select(context => context.Owner.TargetFramework));
        var stages = ReadPathPolicyStages(compilerScratch);
        Assert.Equal(1, stages.Batches);
        Assert.Equal(1, stages.Individual);
    }

    [Fact]
    public async Task LoadAsync_IsolatesReferencesThatBypassFrameworkNegotiation()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Library/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <DefineConstants Condition="'$(TargetFramework)' != ''">$(DefineConstants);EXPLICIT_FRAMEWORK</DefineConstants>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Library/Source.cs", """
            #if EXPLICIT_FRAMEWORK
            public class ExplicitFramework { }
            #else
            public class NegotiatedFramework { }
            #endif
            """);
        var consumers = new Dictionary<string, string>
        {
            ["First"] = "",
            ["Second"] = "",
            ["Pinned"] = "SetTargetFramework=\"TargetFramework=net10.0\"",
            ["Skipped"] = "SkipGetTargetFrameworkProperties=\"True\"",
        };
        foreach (var (name, metadata) in consumers)
        {
            WriteFile(snapshot, $"{name}/Owner.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Library/Library.csproj" {metadata} /></ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Source.cs", $"public class {name} {{ }}");
        }

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, consumers.Keys.Select(name => $"{name}/Source.cs").ToArray(),
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 2, ForcedCaptures: 0),
            ReadPathPolicyStages(compilerScratch));
        Assert.Equal(consumers.Count, contexts.Count);
        foreach (var context in contexts)
        {
            var expected = consumers[GetDeclaredTypeName(context)].Length == 0 ? "NegotiatedFramework" : "ExplicitFramework";
            Assert.NotNull(context.Model.Compilation.GetTypeByMetadataName(expected));
        }
    }

    [Fact]
    public async Task LoadAsync_IsolatesDirectAndTransitiveOverridesWhileOrdinaryReferencesShareABatch()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Library/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <DefineConstants Condition="'$(Variant)' == 'Custom'">$(DefineConstants);CUSTOM</DefineConstants>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Library/Source.cs", """
            #if CUSTOM
            public class CustomLibrary { }
            #else
            public class Library { }
            #endif
            """);
        var selected = new List<string>();
        WriteBridge("Bridge", "AdditionalProperties=\"Variant=Custom\"");
        WriteSelectedConsumer("Indirect", dependency: "Bridge");
        WriteBridge("LateBridge");
        WriteFile(snapshot, "LateBridge/Directory.Build.targets", """
            <Project>
              <Target Name="SelectVariant" BeforeTargets="AssignProjectConfiguration">
                <ItemGroup>
                  <ProjectReference AdditionalProperties="Variant=Custom" />
                </ItemGroup>
              </Target>
            </Project>
            """);
        WriteSelectedConsumer("LateIndirect", dependency: "LateBridge");
        WriteBridge("RestoredBridge");
        WriteFile(snapshot, "RestoredBridge/Directory.Build.targets", """
            <Project>
              <Import Project="../LateBridge/Directory.Build.targets" Condition="Exists('$(BaseIntermediateOutputPath)project.assets.json')" />
            </Project>
            """);
        WriteSelectedConsumer("RestoredIndirect", dependency: "RestoredBridge");
        WriteSelectedConsumer("RestoredMetadata", dependencyType: "CustomLibrary");
        WriteFile(snapshot, "RestoredMetadata/Directory.Build.targets", """
            <Project>
              <ItemGroup Condition="Exists('$(BaseIntermediateOutputPath)project.assets.json')">
                <ProjectReference Update="../Library/Library.csproj" AdditionalProperties="Variant=Custom" />
              </ItemGroup>
            </Project>
            """);
        WriteSelectedConsumer("TaskOutput");
        WriteFile(snapshot, "TaskOutput/Directory.Build.targets", """
            <Project>
              <Target Name="AddOptionalReferences" BeforeTargets="AssignProjectConfiguration" Condition="'$(AddReferences)' == 'true'">
                <CreateItem Include="@(OptionalReference)">
                  <Output TaskParameter="Include" ItemName="ProjectReference" />
                </CreateItem>
              </Target>
            </Project>
            """);
        WriteSelectedConsumer("First", metadata: "GlobalPropertiesToRemove=\";WebPublishProfileFile\"");
        WriteSelectedConsumer("Second", metadata: "AdditionalProperties=\"\" SkipGetTargetFrameworkProperties=\"false\"");
        WriteSelectedConsumer("Replace", metadata: "Properties=\"Variant=Custom\"", dependencyType: "CustomLibrary");
        WriteSelectedConsumer("Platform", metadata: "SetPlatform=\"Platform=AnyCPU\"");
        WriteSelectedConsumer("Config", metadata: "SetConfiguration=\"Configuration=Release\"");
        WriteSelectedConsumer("Remove", metadata: "GlobalPropertiesToRemove=\"WebPublishProfileFile;Variant\"");
        WriteSelectedConsumer("Undefine", metadata: "UndefineProperties=\"Variant\"");

        selected.Sort(StringComparer.Ordinal);
        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, selected.Select(name => $"{name}/Source.cs").ToArray(),
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(selected, contexts.Select(GetDeclaredTypeName));
        Assert.All(contexts, context => Assert.DoesNotContain(context.Model.Compilation.GetDiagnostics(),
            item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        var batchOwners = Directory.EnumerateFiles(snapshot, "batch-owner.txt", SearchOption.AllDirectories)
            .SelectMany(File.ReadAllLines).Order(StringComparer.Ordinal);
        string[] expectedBatchOwners = ["First", "Second"];
        Assert.Equal(expectedBatchOwners, batchOwners);
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1,
            Individual: selected.Count - expectedBatchOwners.Length, ForcedCaptures: 0), ReadPathPolicyStages(compilerScratch));

        void WriteSelectedConsumer(string name, string dependency = "Library", string metadata = "", string? dependencyType = null)
        {
            WriteConsumer(name, dependency, metadata, dependencyType ?? dependency);
            selected.Add(name);
        }

        // Bridges are unchanged dependencies. PrivateAssets prevents a second, default Library
        // build from appearing in the selected caller's reference list.
        void WriteBridge(string name, string metadata = "") =>
            WriteConsumer(name, "Library", $"PrivateAssets=\"all\" {metadata}", "CustomLibrary");

        void WriteConsumer(string name, string dependency, string metadata, string dependencyType)
        {
            WriteFile(snapshot, $"{name}/{name}.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../{dependency}/{dependency}.csproj" {metadata} /></ItemGroup>
                  <Target Name="RecordBatchOwner" AfterTargets="PathPolicyCapture">
                    <WriteLinesToFile File="batch-owner.txt" Lines="$(MSBuildProjectName)" />
                  </Target>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Source.cs", $"public class {name} {{ public static object Create() => new {dependencyType}(); }}");
        }
    }

    [Fact]
    public void BatchDecision_OnlyAdmitsOwnersThatCanShareABuild()
    {
        Assert.Empty(PathPolicyBatchDecision.Completed([]).BatchOwners);
        var singleton = PathPolicyBatchDecision.Completed(["First.csproj"]);
        Assert.Empty(singleton.BatchOwners);
        Assert.Empty(singleton.OwnersToIsolate);
        Assert.False(singleton.RequiresReplan);

        var completed = PathPolicyBatchDecision.Completed(["First.csproj", "Second.csproj"]);
        Assert.Equal(["First.csproj", "Second.csproj"], completed.BatchOwners);
        Assert.Empty(completed.OwnersToIsolate);
        Assert.False(completed.RequiresReplan);
    }

    [Fact]
    public void BatchDecision_InterruptionSkipsTheBuildAndRequiresAtLeastOneCaller()
    {
        var interrupted = PathPolicyBatchDecision.Interrupted(["Caller.csproj"]);

        Assert.True(interrupted.RequiresReplan);
        Assert.Empty(interrupted.BatchOwners);
        Assert.Equal(["Caller.csproj"], interrupted.OwnersToIsolate);
        Assert.Throws<InvalidOperationException>(() => PathPolicyBatchDecision.Interrupted([]));
    }

    [Fact]
    public async Task LoadAsync_SeparatesOwnersWhenRestoreIntroducesAReferenceBetweenThem()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Library/Library.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Library/Source.cs", "public class Library { }");
        WriteFile(snapshot, "Caller/Caller.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup Condition="Exists('$(BaseIntermediateOutputPath)project.assets.json')">
                <ProjectReference Include="../Library/Library.csproj" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "Caller/Source.cs", "public class Caller : Library { }");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, ["Caller/Source.cs", "Library/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(["Caller", "Library"], contexts.Select(GetDeclaredTypeName));
        Assert.NotNull(contexts[0].Model.Compilation.GetTypeByMetadataName("Library"));
        // Building Caller can leave Library up to date, so the SDK may need to recapture its arguments.
        var stages = ReadPathPolicyStages(compilerScratch);
        Assert.Equal(1, stages.Batches);
        Assert.Equal(2, stages.Individual);
    }

    [Fact]
    public async Task LoadAsync_LeavesCyclicProjectReferencesToIndividualSdkDiagnostics()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        foreach (var (name, reference) in new[] { ("First", "Second"), ("Second", "First") })
        {
            WriteFile(snapshot, $"{name}/Owner.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../{reference}/Owner.csproj" /></ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Source.cs", $"public class {name} {{ }}");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, ["First/Source.cs", "Second/Source.cs"],
                TestDotnetHost.ResolveExisting(), compilerScratch, timeout.Token));

        Assert.Contains("SDK compiler-context acquisition failed for 'First/Owner.csproj|net10.0|Release'", error.Message,
            StringComparison.Ordinal);
        var stages = ReadPathPolicyStages(compilerScratch);
        Assert.Equal(0, stages.Batches);
        Assert.Equal(1, stages.Individual);
    }

    [Fact]
    public async Task LoadAsync_SeparatesTransitiveOwnersAndCapturesEachBatchWithoutIndividualRetries()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Bridge/Bridge.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../First/First.csproj" />
                <ProjectReference Include="../Second/Second.csproj" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "Bridge/Bridge.cs", "public class Bridge : First { public Second Value => new Second(); }");
        foreach (var name in new[] { "First", "Second" })
        {
            WriteFile(snapshot, $"{name}/{name}.csproj", MinimalSdkProject);
            WriteFile(snapshot, $"{name}/Library.cs", $"public class {name} {{ }}");
            WriteFile(snapshot, $"{name}Client/Client.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Bridge/Bridge.csproj" /></ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}Client/Client.cs", $"public class {name}Client : Bridge {{ }}");
        }

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot,
            ["First/Library.cs", "FirstClient/Client.cs", "Second/Library.cs", "SecondClient/Client.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(["First", "FirstClient", "Second", "SecondClient"], contexts.Select(GetDeclaredTypeName));
        Assert.All(contexts, context => Assert.DoesNotContain(context.Model.Compilation.GetDiagnostics(),
            item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 2, Individual: 0, ForcedCaptures: 0),
            ReadPathPolicyStages(compilerScratch));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadAsync_CapturesParentBeforeNestedBuildOutputsEnterItsCompileGlob(bool individualParent)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string parent = "src/Parent.csproj";
        const string child = "src/nested/Child.csproj";
        const string source = "src/nested/Shared.cs";
        WriteFile(snapshot, parent, MinimalSdkProject);
        WriteFile(snapshot, child, MinimalSdkProject);
        WriteFile(snapshot, source, "public class Shared { }");
        WriteFile(snapshot, "Other/Other.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Other/Other.cs", "public class Other { }");
        // Force the parent down the individual path while the child and Other can still batch.
        if (individualParent)
            WriteFile(snapshot, "src/MSBuild.rsp", "-p:DefineConstants=PARENT");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, [source, "Other/Other.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal([parent, child], contexts.Where(context => context.Path == source)
            .Select(context => context.Owner.EntryPath));
        var stages = ReadPathPolicyStages(compilerScratch);
        Assert.Equal(1, stages.Individual);
        Assert.Equal(1, stages.Batches);
    }

    [Fact]
    public async Task LoadAsync_CapturesParentBeforeABatchBuildsAnUnselectedNestedDependency()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "src/Parent.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/Parent.cs", "public class Parent { }");
        WriteFile(snapshot, "src/MSBuild.rsp", "-p:DefineConstants=PARENT");
        WriteFile(snapshot, "src/nested/Child.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/nested/Child.cs", "public class Child { }");
        WriteFile(snapshot, "Bridge/Bridge.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../src/nested/Child.csproj" /></ItemGroup>
            </Project>
            """);
        foreach (var name in new[] { "First", "Second" })
        {
            WriteFile(snapshot, $"{name}/{name}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Bridge/Bridge.csproj" /></ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Client.cs", $"public class {name} : Child {{ }}");
        }

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot,
            ["src/Parent.cs", "First/Client.cs", "Second/Client.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(["First", "Second", "Parent"], contexts.Select(GetDeclaredTypeName));
        Assert.Equal(1, ReadPathPolicyStages(compilerScratch).Batches);
    }

    [Fact]
    public async Task LoadAsync_BuildsAnUnselectedParentDependencyBeforeItsNestedProject()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "src/Parent.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/Parent.cs", "public class Parent { }");
        WriteFile(snapshot, "src/nested/Child.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/nested/Child.cs", "public class Child { }");
        WriteFile(snapshot, "Consumer/Consumer.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../src/Parent.csproj" /></ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "Consumer/Consumer.cs", "public class Consumer : Parent { }");
        WriteFile(snapshot, "Consumer/MSBuild.rsp", "-p:DefineConstants=CONSUMER");
        WriteFile(snapshot, "Other/Other.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Other/Other.cs", "public class Other { }");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, ["Consumer/Consumer.cs", "Other/Other.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None,
            expandOwners: ["src/nested/Child.csproj"]);

        Assert.Equal(["Consumer", "Other", "Child"], contexts.Select(GetDeclaredTypeName));
        Assert.Equal(1, ReadPathPolicyStages(compilerScratch).Batches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadAsync_OrdersNestedOwnersAfterRestoreRevealsAnEnclosingDependency(bool transitive)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "src/Parent.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/Parent.cs", "public class Parent { }");
        WriteFile(snapshot, "src/nested/Child.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/nested/Child.cs", "public class Child { }");
        WriteFile(snapshot, "Other/Other.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Other/Source.cs", "public class Other { }");
        WriteFile(snapshot, "Bridge/Bridge.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../src/Parent.csproj" /></ItemGroup>
            </Project>
            """);
        var dependency = transitive ? "Bridge/Bridge.csproj" : "src/Parent.csproj";
        WriteFile(snapshot, "zCaller/Caller.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup Condition="Exists('$(BaseIntermediateOutputPath)project.assets.json')">
                <ProjectReference Include="../{dependency}" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "zCaller/Source.cs", "public class Caller : Parent { }");

        // Expanding the child alone leaves the parent unselected. The caller sorts after the child.
        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, ["zCaller/Source.cs", "Other/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None,
            expandOwners: ["src/nested/Child.csproj"]);

        Assert.Equal(["Other", "Child", "Caller"], contexts.Select(GetDeclaredTypeName));
        Assert.NotNull(contexts[^1].Model.Compilation.GetTypeByMetadataName("Parent"));
        // The first traversal stops after restore. The child and Other can still build together.
        Assert.Equal(new PathPolicyStageSummary(Inventory: 2, Batches: 2, Individual: 1, ForcedCaptures: 0),
            ReadPathPolicyStages(compilerScratch));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadAsync_BuildsTargetCreatedParentReferencesBeforeNestedProjects(bool restoredImport)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "src/Parent.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/Parent.cs", "public class Parent { }");
        WriteFile(snapshot, "src/nested/Child.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/nested/Child.cs", "public class Child { }");
        WriteFile(snapshot, "Other/Other.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Other/Source.cs", "public class Other { }");
        WriteFile(snapshot, "zCaller/Reference.targets", """
            <Project>
              <Target Name="AddParent" BeforeTargets="_GenerateRestoreProjectPathItemsPerFramework;_GenerateRestoreProjectSpec;PrepareForBuild">
                <ItemGroup><ProjectReference Include="../src/Parent.csproj" /></ItemGroup>
              </Target>
            </Project>
            """);
        var condition = restoredImport ? "Exists('$(BaseIntermediateOutputPath)project.assets.json')" : "true";
        WriteFile(snapshot, "zCaller/Caller.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Import Project="Reference.targets" Condition="{condition}" />
            </Project>
            """);
        WriteFile(snapshot, "zCaller/Source.cs", "public class Caller : Parent { }");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, ["zCaller/Source.cs", "Other/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None,
            expandOwners: ["src/nested/Child.csproj"]);

        Assert.Equal(["Other", "Child", "Caller"], contexts.Select(GetDeclaredTypeName));
        Assert.NotNull(contexts[^1].Model.Compilation.GetTypeByMetadataName("Parent"));
        var stages = ReadPathPolicyStages(compilerScratch);
        Assert.Equal(1, stages.Individual);
        Assert.Equal(restoredImport ? 2 : 1, stages.Batches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadAsync_RestoresLaterOwnersBeforeBuildingANestedFrameworkGroup(bool individualCaller)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string library = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup>
            </Project>
            """;
        WriteFile(snapshot, "First/First.csproj", library);
        WriteFile(snapshot, "First/Source.cs", "public class First { }");
        WriteFile(snapshot, "src/Parent.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/Parent.cs", "public class Parent { }");
        WriteFile(snapshot, "src/nested/Child.csproj", library);
        WriteFile(snapshot, "src/nested/Child.cs", "public class Child { }");
        WriteFile(snapshot, "zCaller/Caller.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup Condition="Exists('$(BaseIntermediateOutputPath)project.assets.json')">
                <ProjectReference Include="../src/Parent.csproj" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "zCaller/Source.cs", "public class Caller : Parent { }");
        WriteFile(snapshot, "zPeer/Peer.csproj", MinimalSdkProject);
        WriteFile(snapshot, "zPeer/Source.cs", "public class Peer { }");
        if (individualCaller)
            WriteFile(snapshot, "zCaller/MSBuild.rsp", "-p:DefineConstants=INDIVIDUAL");

        // Only the later net10.0 restore exposes Parent. Child's generated attributes would enter its glob.
        var contexts = await PathPolicyCompilation.LoadAsync(snapshot,
            ["First/Source.cs", "zCaller/Source.cs", "zPeer/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None,
            expandOwners: ["src/nested/Child.csproj"]);

        Assert.Equal(["First", "Child", "Caller", "Peer"], contexts.Select(GetDeclaredTypeName));
        Assert.NotNull(contexts[2].Model.Compilation.GetTypeByMetadataName("Parent"));
        var stages = ReadPathPolicyStages(compilerScratch);
        Assert.Equal(individualCaller ? 3 : 2, stages.Restores);
        Assert.Equal(1, stages.Batches);
        Assert.Equal(2, stages.Individual);
    }

    [Fact]
    public async Task LoadAsync_OrderingRestoreUsesTheLockedDependencyFramework()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Library/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>netstandard2.1</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Library/Source.cs", "public class Library { }");
        WriteFile(snapshot, "Library/packages.lock.json", """
            { "version": 1, "dependencies": { ".NETStandard,Version=v2.1": {} } }
            """);
        WriteFile(snapshot, "src/Owner.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/nested/Child.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../../Library/Library.csproj" /></ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "src/nested/packages.lock.json", """
            { "version": 1, "dependencies": { "net10.0": { "library": { "type": "Project" } } } }
            """);
        WriteFile(snapshot, "src/nested/Child.cs", "public class Child : Library { }");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, ["Library/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None, expandOwners: ["src/nested/Child.csproj"]);

        Assert.Equal(["netstandard2.1", "net10.0"], contexts.Select(context => context.Owner.TargetFramework));
        Assert.Equal(2, ReadPathPolicyStages(compilerScratch).Restores);
    }

    [Fact]
    public async Task LoadAsync_StopsBeforeCompilationWhenAnIndividualOrderingRestoreFails()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "src/Parent.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/nested/Child.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="RejectRestore" BeforeTargets="Restore">
                <Error Text="Child restore failed" />
              </Target>
            </Project>
            """);
        WriteFile(snapshot, "src/nested/Source.cs", "public class Shared { }");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, ["src/nested/Source.cs"],
                TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Contains("SDK restore for compiler ordering failed for 'src/nested/Child.csproj'", error.Message, StringComparison.Ordinal);
        Assert.Contains("Child restore failed", error.Message, StringComparison.Ordinal);
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 0, Individual: 0, ForcedCaptures: 0, Restores: 2),
            ReadPathPolicyStages(compilerScratch));
    }

    [Fact]
    public async Task LoadAsync_BatchesAnOwnerWithALateSourceOnceWithoutExpandingIt()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "App/App.csproj", ProjectWithLateSource);
        WriteFile(snapshot, "App/Anchor.cs", "public class Anchor { }");
        WriteFile(snapshot, "App/Late.cs", "public class Late { }");
        WriteFile(snapshot, "App/Unrequested.cs", "public class Unrequested { }");
        WriteFile(snapshot, "Other/Other.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Other/Source.cs", "public class Other { }");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, ["App/Anchor.cs", "App/Late.cs", "Other/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(["Anchor", "Late", "Other"], contexts.Select(GetDeclaredTypeName));
        Assert.All(contexts, context => Assert.False(context.ExpandedOwner));
        Assert.Same(contexts[0].Model.Compilation, contexts[1].Model.Compilation);
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 0, ForcedCaptures: 0),
            ReadPathPolicyStages(compilerScratch));
    }

    [Fact]
    public async Task LoadAsync_OrdersAnEnclosingFallbackOwnerBeforeItsNestedProject()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        WriteFile(snapshot, "src/Parent.csproj", ProjectWithLateSource);
        WriteFile(snapshot, "src/Late.cs", "public class Late { }");
        WriteFile(snapshot, "src/nested/Child.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/nested/Child.cs", "public class Child { }");

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, ["src/Late.cs"],
            TestDotnetHost.ResolveExisting(), TestPathUtils.PathUnder(scratch.Root, "compiler"), CancellationToken.None,
            expandOwners: ["src/nested/Child.csproj"]);

        Assert.Equal(["Late", "Child"], contexts.Select(GetDeclaredTypeName));
    }

    [Fact]
    public async Task LoadAsync_PreservesTheSdkBuildWhenTheParentReferencesItsNestedProject()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "src/Parent.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <Compile Remove="nested/**/*.cs" />
                <ProjectReference Include="nested/Child.csproj" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "src/Parent.cs", "public class Parent : Child { }");
        WriteFile(snapshot, "src/nested/Child.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/nested/Child.cs", "public class Child { }");

        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, ["src/Parent.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Equal("Parent", GetDeclaredTypeName(context));
        Assert.DoesNotContain(context.Model.Compilation.GetDiagnostics(),
            item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task LoadAsync_BatchesSharedDependenciesAndPreservesEachCompilerContext()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Shared Lib/Shared.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <IsReferenceBuild Condition="'$(TargetFramework)' == ''">true</IsReferenceBuild>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <Target Name="RecordBuild" BeforeTargets="Build" Condition="'$(IsReferenceBuild)' == 'true'">
                <WriteLinesToFile File="builds.txt" Lines="$(Configuration)" />
              </Target>
            </Project>
            """);
        WriteFile(snapshot, "Shared Lib/Shared.cs", "public class Shared { }");
        WriteFile(snapshot, "Linked.cs", """
            #if TEST_OWNER
            public class TestOwner : Shared { }
            #else
            public class ProductionOwner : Shared { }
            #endif
            """);
        foreach (var owner in new[] { "Production", "Tests" })
        {
            WriteFile(snapshot, $"{owner}/Consumer.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsTestProject Condition="'$(MSBuildProjectName)' == 'Consumer' and $(MSBuildProjectDirectory.EndsWith('Tests'))">true</IsTestProject>
                    <DefineConstants Condition="'$(IsTestProject)' == 'true'">$(DefineConstants);TEST_OWNER</DefineConstants>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../Shared Lib/Shared.csproj" />
                    <Compile Include="../Linked.cs" />
                  </ItemGroup>
                  <Target Name="RemoveAfterCompilation" AfterTargets="Build">
                    <ItemGroup><Compile Remove="../Linked.cs" /></ItemGroup>
                  </Target>
                </Project>
                """);
        }

        Task<IReadOnlyList<PathPolicySourceContext>> LoadAsync() =>
            PathPolicyCompilation.LoadAsync(snapshot, ["Shared Lib/Shared.cs", "Linked.cs"],
                TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        var contexts = await LoadAsync();

        // The two consumers share one native reference build. The explicit owner has its own capture.
        Assert.Equal(["Release"], File.ReadAllLines(TestPathUtils.PathUnder(snapshot, "Shared Lib", "builds.txt")));
        var stages = ReadPathPolicyStages(compilerScratch);
        Assert.Equal(1, stages.Inventory);
        Assert.Equal(1, stages.Batches);
        Assert.Equal(1, stages.Individual);
        Assert.Equal(["ProductionOwner", "TestOwner", "Shared"], contexts.Select(GetDeclaredTypeName));
        Assert.Equal([false, true, false], contexts.Select(context => context.IsTest));
        Assert.All(contexts, context => Assert.DoesNotContain(context.Model.Compilation.GetDiagnostics(),
            item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));

        // Incremental builds can omit compiler arguments. A second pass must still bind every owner.
        var warm = await LoadAsync();
        Assert.Equal(contexts.Select(context => context.Owner), warm.Select(context => context.Owner));
        Assert.Equal(contexts.Select(GetDeclaredTypeName), warm.Select(GetDeclaredTypeName));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("'$(TargetFramework)' == ''")]
    public async Task LoadAsync_PreservesCustomImportsOnUnselectedDependencies(string condition)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Library/Library.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup Condition="{condition}">
                <CustomAfterMicrosoftCommonTargets>$(MSBuildProjectDirectory)/Library.targets</CustomAfterMicrosoftCommonTargets>
              </PropertyGroup>
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Library/Library.targets", """
            <Project>
              <PropertyGroup><DefineConstants>$(DefineConstants);LIBRARY_IMPORT</DefineConstants></PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Library/Library.cs", """
            #if !LIBRARY_IMPORT
            #error The dependency's own import must run
            #endif
            public class Library { }
            """);
        foreach (var name in new[] { "First", "Second" })
        {
            WriteFile(snapshot, $"{name}/Owner.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Source.cs", $"public class {name} : Library {{ }}");
        }

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, ["First/Source.cs", "Second/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(["First", "Second"], contexts.Select(GetDeclaredTypeName));
    }

    [Fact]
    public async Task LoadAsync_SeparatesOwnersThatReplaceTheCaptureImportWithAMissingFile()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        WriteFile(snapshot, "Custom/Owner.csproj", """
            <Project Sdk="Microsoft.NET.Sdk" TreatAsLocalProperty="CustomAfterMicrosoftCommonTargets">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <CustomAfterMicrosoftCommonTargets>optional.targets</CustomAfterMicrosoftCommonTargets>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Custom/Source.cs", "public class Custom { }");
        foreach (var name in new[] { "First", "Second" })
        {
            WriteFile(snapshot, $"{name}/Owner.csproj", MinimalSdkProject);
            WriteFile(snapshot, $"{name}/Source.cs", $"public class {name} {{ }}");
        }

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot,
            ["Custom/Source.cs", "First/Source.cs", "Second/Source.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(["Custom", "First", "Second"], contexts.Select(GetDeclaredTypeName));
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 1, ForcedCaptures: 0),
            ReadPathPolicyStages(compilerScratch));
    }

    [Fact]
    public async Task LoadAsync_FailsTheEntireBatchIfOneSelectedProjectCannotCompile()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        foreach (var name in new[] { "Valid", "Broken" })
            WriteFile(snapshot, $"{name}/Owner.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Valid/Source.cs", "public class Valid { }");
        WriteFile(snapshot, "Broken/Source.cs", "public class Broken : MissingBase { }");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, ["Valid/Source.cs", "Broken/Source.cs"],
                TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Contains("SDK compiler-context acquisition failed for 'Broken/Owner.csproj|net10.0|Release'", error.Message,
            StringComparison.Ordinal);
        Assert.Contains("MissingBase", error.Message, StringComparison.Ordinal);
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 0, ForcedCaptures: 0),
            ReadPathPolicyStages(compilerScratch));
    }

    [Fact]
    public async Task LoadAsync_ExpandsMultiTargetProjectReferencesAndCapturesWarmCompilerArguments()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");

        WriteFile(snapshot, "Contracts/Contracts.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <LangVersion>latest</LangVersion>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Contracts/SharedContract.cs", """
            namespace PathPolicyFixture.Contracts;
            public sealed class SharedContract
            {
                public string Value => "shared";
            }
            """);
        WriteFile(snapshot, "Consumer/Consumer.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../Contracts/Contracts.csproj" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "Consumer/Consumer.cs", """
            namespace PathPolicyFixture.Consumer;
            public sealed class Consumer
            {
                public string Read() => new PathPolicyFixture.Contracts.SharedContract().Value;
            }
            """);

        var expandedOwners = new[] { "Contracts/Contracts.csproj", "Consumer/Consumer.csproj" };
        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, [], TestDotnetHost.ResolveExisting(),
            compilerScratch, CancellationToken.None, expandOwners: expandedOwners);

        var contractContexts = contexts.Where(context => context.Path == "Contracts/SharedContract.cs").ToArray();
        Assert.Equal(2, contractContexts.Length);
        Assert.Contains(contractContexts, context => context.Owner.TargetFramework == "net10.0");
        Assert.Contains(contractContexts, context => context.Owner.TargetFramework == "netstandard2.0");
        Assert.All(contractContexts, context => Assert.Equal("SharedContract", GetDeclaredTypeName(context)));

        var consumerContext = Assert.Single(contexts, context => context.Path == "Consumer/Consumer.cs");
        Assert.Equal(new PathPolicyOwner("Consumer/Consumer.csproj", "net10.0", "Release"), consumerContext.Owner);
        Assert.Equal("Consumer", GetDeclaredTypeName(consumerContext));

        var logs = TestPathUtils.PathUnder(compilerScratch, PathPolicyLogDirectoryName);
        Directory.Delete(logs, recursive: true);
        var warmedContexts = await PathPolicyCompilation.LoadAsync(snapshot, [], TestDotnetHost.ResolveExisting(),
            compilerScratch, CancellationToken.None, expandOwners: expandedOwners);

        Assert.Equal(contexts.Select(context => (context.Path, context.Owner)),
            warmedContexts.Select(context => (context.Path, context.Owner)));
        Assert.True(File.Exists(TestPathUtils.PathUnder(snapshot, "Consumer", "packages.lock.json")));
        var stages = ReadPathPolicyStages(compilerScratch);
        Assert.Equal(0, stages.Batches);
        Assert.Equal(3, stages.Individual);
        Assert.True(stages.ForcedCaptures > 0);
    }

    [Fact]
    public async Task LoadAsync_UsesAuthoredConsumerSettingsWithoutRepositoryDirectoryBuildImports()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string consumer = "tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/consumer/Packaged";
        const string source = consumer + "/Consumer.cs";
        WriteFile(snapshot, "Directory.Build.props", "<Project><PropertyGroup><DefineConstants>REPOSITORY_ONLY</DefineConstants></PropertyGroup></Project>");
        WriteFile(snapshot, "Directory.Build.targets", """
            <Project>
              <Target Name="AssertNotExternalConsumer" BeforeTargets="CoreCompile">
                <Error Text="The authored package consumer must not import repository targets." />
              </Target>
            </Project>
            """);
        WriteFile(snapshot, consumer + "/Packaged.csproj", MinimalSdkProject);
        WriteFile(snapshot, source, """
            #if REPOSITORY_ONLY
            #error Repository props do not describe an external package consumer.
            #endif
            public sealed class ExternalConsumer { }
            """);

        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, [source],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Equal("ExternalConsumer", GetDeclaredTypeName(context));
        Assert.Equal(new PathPolicyOwner(consumer + "/Packaged.csproj", "net10.0", "Release"), context.Owner);
    }

    [Fact]
    public async Task LoadAsync_ResolvesExplicitAndGlobbedFileBasedIncludes()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");

        WriteFile(snapshot, "Scripts/App.cs", """
            // A real directive can follow a comment.
            /* leading
               block comment */
            #:property RestorePackagesWithLockFile=true
            #:project ../Reference/Reference.csproj
            #:include Included/ExplicitSource.cs
            #:include Included/Nested/**/*.cs

            global::System.Console.WriteLine(
                PathPolicyFixture.Script.ExplicitSource.Value + PathPolicyFixture.Script.GlobbedSource.Value
                + PathPolicyFixture.Reference.ReferenceValue.Value);
            """);
        WriteFile(snapshot, "Scripts/Unrelated.cs", """
            #!/usr/bin/env dotnet
            global::System.Console.WriteLine("unrelated");
            """);
        WriteFile(snapshot, "Reference/Reference.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Reference/ReferenceValue.cs", """
            namespace PathPolicyFixture.Reference;
            public static class ReferenceValue
            {
                public static string Value => "project";
            }
            """);
        WriteFile(snapshot, "Scripts/Included/ExplicitSource.cs", """
            namespace PathPolicyFixture.Script;
            public static class ExplicitSource
            {
                public static string Value => "explicit";
            }
            """);
        WriteFile(snapshot, "Scripts/Included/Nested/Deeper/GlobbedSource.cs", """
            namespace PathPolicyFixture.Script;
            public static class GlobbedSource
            {
                public static string Value => "globbed";
            }
            """);

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot,
            ["Scripts/Included/ExplicitSource.cs", "Scripts/Included/Nested/Deeper/GlobbedSource.cs"],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(2, contexts.Count);
        Assert.All(contexts, context => Assert.Equal(new PathPolicyOwner("Scripts/App.cs", "net10.0", "Release"), context.Owner));
        Assert.NotNull(contexts[0].Model.Compilation.GetTypeByMetadataName(
            "PathPolicyFixture.Reference.ReferenceValue"));
        Assert.Equal("ExplicitSource", GetDeclaredTypeName(
            Assert.Single(contexts, context => context.Path == "Scripts/Included/ExplicitSource.cs")));
        Assert.Equal("GlobbedSource", GetDeclaredTypeName(
            Assert.Single(contexts, context => context.Path == "Scripts/Included/Nested/Deeper/GlobbedSource.cs")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(snapshot, "Scripts", "packages.lock.json")));

        var expanded = await PathPolicyCompilation.LoadAsync(snapshot, [], TestDotnetHost.ResolveExisting(),
            compilerScratch, CancellationToken.None, expandOwners: ["Scripts/App.cs", "Reference/Reference.csproj"]);

        Assert.Equal(
            ["Reference/ReferenceValue.cs", "Scripts/App.cs", "Scripts/Included/ExplicitSource.cs", "Scripts/Included/Nested/Deeper/GlobbedSource.cs"],
            expanded.Select(context => context.Path));
    }

    [Fact]
    public async Task LoadAsync_AssignsExplicitlyExcludedIssue164FixturesToTheirTestProjectOwners()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string docsProject = "Web/ForgeTrust.AppSurface.Docs.Tests/ForgeTrust.AppSurface.Docs.Tests.csproj";
        const string razorProject = "Web/ForgeTrust.RazorWire.IntegrationTests/ForgeTrust.RazorWire.IntegrationTests.csproj";
        const string issueFixtures = "TestData/Issue164CSharpApi/**/*.cs";

        WriteFile(snapshot, docsProject, ExcludedFixtureTestProject(issueFixtures));
        WriteFile(snapshot, "Web/ForgeTrust.AppSurface.Docs.Tests/Anchor.cs", "namespace PathPolicyFixture.Docs; public sealed class Anchor { }");
        WriteFile(snapshot, razorProject, ExcludedFixtureTestProject(issueFixtures));
        WriteFile(snapshot, "Web/ForgeTrust.RazorWire.IntegrationTests/Anchor.cs", "namespace PathPolicyFixture.Razor; public sealed class Anchor { }");

        var fixtures = new[]
        {
            (Path: "Web/ForgeTrust.AppSurface.Docs.Tests/TestData/Issue164CSharpApi/ApiFixtures.cs", Type: "FixtureService"),
            (Path: "Web/ForgeTrust.AppSurface.Docs.Tests/TestData/Issue164CSharpApi/ChildFixtures.cs", Type: "ChildFixture"),
            (Path: "Web/ForgeTrust.RazorWire.IntegrationTests/TestData/Issue164CSharpApi/ApiFixtures.cs", Type: "FixtureService"),
            (Path: "Web/ForgeTrust.RazorWire.IntegrationTests/TestData/Issue164CSharpApi/ChildFixtures.cs", Type: "ChildFixture"),
        };

        foreach (var fixture in fixtures)
        {
            var repositorySource = TestPathUtils.PathUnder(FindRepositoryRoot(), fixture.Path.Split('/'));
            WriteFile(snapshot, fixture.Path, File.ReadAllText(repositorySource));
        }

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, fixtures.Select(fixture => fixture.Path).ToArray(),
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal(fixtures.Length, contexts.Count);
        foreach (var fixture in fixtures)
        {
            var context = Assert.Single(contexts, candidate => candidate.Path == fixture.Path);
            var project = fixture.Path.StartsWith("Web/ForgeTrust.AppSurface.Docs.Tests/", StringComparison.Ordinal)
                ? docsProject
                : razorProject;
            var fixtureDirectory = Path.GetDirectoryName(fixture.Path)!.Replace('\\', '/');
            Assert.Equal(new PathPolicyOwner(project, "net10.0", "Release", fixtureDirectory), context.Owner);
            Assert.Equal($"{project}|net10.0|Release|fixture:{fixtureDirectory}", context.Owner.ToString());
            Assert.True(context.IsTest);
            Assert.Equal(fixture.Type, GetDeclaredTypeName(context));
        }
    }

    [Fact]
    public async Task LoadAsync_RejectsAnExplicitFixtureWithAMissingCompilerProject()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string source = "Web/ForgeTrust.AppSurface.Docs.Tests/TestData/Issue164CSharpApi/ApiFixtures.cs";
        WriteFile(snapshot, source, "public sealed class UnownedFixture { }");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, [source], TestDotnetHost.ResolveExisting(),
                compilerScratch, CancellationToken.None));

        Assert.Contains("Path policy could not find the compiler project for explicit fixtures", error.Message, StringComparison.Ordinal);
        Assert.Contains("Web/ForgeTrust.AppSurface.Docs.Tests/ForgeTrust.AppSurface.Docs.Tests.csproj", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_RejectsAnSdkCompileInputOutsideTheSnapshot()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");

        WriteFile(snapshot, "Boundary/Boundary.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Inside.cs" />
                <Compile Include="../../outside/External.cs" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "Boundary/Inside.cs", "namespace PathPolicyFixture.Boundary; public sealed class Inside { }");
        WriteFile(scratch.Root, "outside/External.cs", "namespace PathPolicyFixture.External; public sealed class External { }");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, ["Boundary/Inside.cs"], TestDotnetHost.ResolveExisting(),
                compilerScratch, CancellationToken.None));

        Assert.Contains("Compiler source is outside this snapshot, scratch outputs, and restored packages", exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_RejectsExplicitFixtureDriftIntoTheMainCompileItems()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string docs = "Web/ForgeTrust.AppSurface.Docs.Tests";
        const string source = docs + "/TestData/Issue164CSharpApi/ApiFixtures.cs";
        WriteFile(snapshot, docs + "/ForgeTrust.AppSurface.Docs.Tests.csproj", MinimalSdkProject);
        WriteFile(snapshot, source, "public sealed class MisownedFixture { }");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, [source], TestDotnetHost.ResolveExisting(),
                compilerScratch, CancellationToken.None));

        Assert.Contains("Explicit compiler fixtures unexpectedly became normal Compile items", error.Message, StringComparison.Ordinal);
        Assert.Contains(source, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveReferencePath_UsesTheCompilerBaseBeforeOrderedLibraryDirectories()
    {
        using var scratch = new ScratchDirectory();
        var project = TestPathUtils.PathUnder(scratch.Root, "project");
        var firstLibrary = TestPathUtils.PathUnder(scratch.Root, "lib1");
        var secondLibrary = TestPathUtils.PathUnder(scratch.Root, "lib2");
        const string core = "Core.dll";
        WriteFile(project, core, "");
        WriteFile(secondLibrary, core, "");
        WriteFile(secondLibrary, "Shared.dll", "");
        var libraries = new[] { firstLibrary, secondLibrary };

        Assert.Equal(TestPathUtils.PathUnder(project, core), PathPolicyCompilation.ResolveReferencePath(core, project, libraries));
        Assert.Equal(TestPathUtils.PathUnder(secondLibrary, "Shared.dll"),
            PathPolicyCompilation.ResolveReferencePath("Shared.dll", project, libraries));
        Assert.Null(PathPolicyCompilation.ResolveReferencePath("Missing.dll", project, libraries));
        Assert.Null(PathPolicyCompilation.ResolveReferencePath(TestPathUtils.PathUnder(project, "Missing.dll"), project, libraries));
        Assert.Null(PathPolicyCompilation.ResolveReferencePath("", project, libraries));
    }

    [Fact]
    public void ResolveGeneratedFilesDirectory_UsesSdkPathSeparatorsAndRejectsExternalOutputs()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        var project = TestPathUtils.PathUnder(snapshot, "Project", "Example.csproj");
        const string owner = "Project/Example.csproj|net10.0|Release";

        Assert.Equal(TestPathUtils.PathUnder(snapshot, "Project", "obj", "generated"),
            PathPolicyCompilation.ResolveGeneratedFilesDirectory(@"obj\generated", project, snapshot, compilerScratch, owner));
        var approved = TestPathUtils.PathUnder(compilerScratch, "generated");
        Assert.Equal(approved,
            PathPolicyCompilation.ResolveGeneratedFilesDirectory(approved, project, snapshot, compilerScratch, owner));
        var external = Assert.Throws<InvalidOperationException>(() => PathPolicyCompilation.ResolveGeneratedFilesDirectory(
            TestPathUtils.PathUnder(scratch.Root, "outside"), project, snapshot, compilerScratch, owner));
        Assert.Contains("outside this snapshot and its scratch outputs", external.Message, StringComparison.Ordinal);
        var missing = Assert.Throws<InvalidOperationException>(() =>
            PathPolicyCompilation.ResolveGeneratedFilesDirectory("", project, snapshot, compilerScratch, owner));
        Assert.Contains("SDK returned no compiler-generated source directory", missing.Message, StringComparison.Ordinal);
    }

    private static string ExcludedFixtureTestProject(string fixturePattern) => $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <IsTestProject>true</IsTestProject>
            <Nullable>enable</Nullable>
          </PropertyGroup>
          <ItemGroup>
            <Compile Remove="{fixturePattern}" />
          </ItemGroup>
        </Project>
        """;

    private static string GetDeclaredTypeName(PathPolicySourceContext context)
    {
        var declaration = Assert.Single(context.Model.SyntaxTree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>());
        return context.Model.GetDeclaredSymbol(declaration)?.Name
            ?? throw new InvalidOperationException($"No declared class symbol was available for '{context.Path}'.");
    }

    private static PathPolicyStageSummary ReadPathPolicyStages(string compilerScratch)
    {
        var logs = TestPathUtils.PathUnder(compilerScratch, PathPolicyLogDirectoryName);
        var inventory = 0;
        var restores = 0;
        var batches = 0;
        var individual = 0;
        var forced = 0;
        var stages = Directory.EnumerateFiles(logs, "path-policy-*.log")
            .Select(file => Path.GetFileNameWithoutExtension(file));
        foreach (var stage in stages)
        {
            if (stage.EndsWith("-capture", StringComparison.Ordinal))
                forced++;
            else if (stage.StartsWith("path-policy-items", StringComparison.Ordinal)
                || stage.StartsWith("path-policy-script-items-", StringComparison.Ordinal))
                inventory++;
            else if (stage.StartsWith("path-policy-restore-", StringComparison.Ordinal))
                restores++;
            else if (stage.StartsWith("path-policy-batch-", StringComparison.Ordinal))
                batches++;
            else if (stage.StartsWith("path-policy-compile-", StringComparison.Ordinal)
                || stage.StartsWith("path-policy-script-", StringComparison.Ordinal))
                individual++;
            else
                Assert.Fail($"Unrecognized path policy stage '{stage}'.");
        }
        return new(inventory, batches, individual, forced, restores);
    }

    private readonly record struct PathPolicyStageSummary(int Inventory, int Batches, int Individual, int ForcedCaptures, int Restores = 0);

    private static void WriteFile(string root, string relativePath, string contents)
    {
        var path = TestPathUtils.PathUnder(root, relativePath.Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }

    private static string FindRepositoryRoot([CallerFilePath] string sourceFile = "")
        => TestPathUtils.FindRepoRoot(sourceFile);

    private static string PhysicalTemporaryDirectory()
    {
        var temporaryDirectory = Path.GetFullPath(Path.GetTempPath());
        if (OperatingSystem.IsMacOS() && temporaryDirectory.StartsWith("/var/", StringComparison.Ordinal))
        {
            return TestPathUtils.PathUnder("/private/var",
                temporaryDirectory["/var/".Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries));
        }

        return temporaryDirectory;
    }

    private sealed class ScratchDirectory : IDisposable
    {
        internal string Root { get; } = TestPathUtils.PathUnder(PhysicalTemporaryDirectory(),
            "appsurface-path-policy-context-" + Guid.NewGuid().ToString("N"));

        internal ScratchDirectory()
        {
            Directory.CreateDirectory(Root);
            TestSdkSelection.CopyTo(Root);
        }

        public void Dispose() => NativeEvidenceTestDirectory.Delete(Root);
    }
}
