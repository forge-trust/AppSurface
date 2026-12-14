using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class PathPolicyCompilerContextTests
{
    [Fact]
    public void HistoricalBaseline_MatchesTheCheckedInCommit()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var file = TestPathUtils.PathUnder(repository, "tests", "config-key-compatibility", "baseline-commit.txt");

        Assert.Equal(File.ReadAllText(file).TrimEnd('\r', '\n'), PathPolicyFixtureFeed.ReadHistoricalCommit());
    }

    [Theory]
    [InlineData("tests/config-key-compatibility/candidate-bootstrap/CandidateBootstrap.csproj", "ConfigCandidate", true)]
    [InlineData("tests/config-key-compatibility/previous-consumer/PreviousConsumer.csproj", "ConfigHistorical", true)]
    [InlineData("tests/config-key-compatibility/previous-provider-plugin/PreviousProviderPlugin.csproj", "ConfigHistorical", true)]
    [InlineData("tests/fixtures/docs-concept-consumer/DocsConceptConsumer.csproj", "DocsCandidate", false)]
    [InlineData("tests/fixtures/docs-native-consumer/Bridge/DocsNativeBridge.csproj", "DocsCandidate", false)]
    [InlineData("tests/fixtures/docs-native-consumer/Direct/DocsNativeDirect.csproj", "DocsCandidate", false)]
    [InlineData("tests/fixtures/docs-native-consumer/Transitive/DocsNativeTransitive.csproj", "DocsCandidate", false)]
    [InlineData("tests/fixtures/docs-native-consumer/Unrelated.csproj", null, false)]
    [InlineData("tests/unmapped/Consumer.csproj", null, false)]
    public void GetPackageFamily_SelectsTheMatchingFixture(string path, string? family, bool usesCompatibilityInputs)
    {
        Assert.Equal(family, PathPolicyFixtureFeed.GetPackageFamily(path)?.ToString());
        Assert.Equal(usesCompatibilityInputs, PathPolicyCompatibilityInputs.AppliesTo(path));
    }

    [Theory]
    [InlineData("Bad Id\tpackages/one/One.csproj\tOneVersion")]
    [InlineData("One\tpackages/one/One.csproj")]
    [InlineData("One\tpackages/one/One.csproj\tBad-Version")]
    [InlineData("One\t../One.csproj\tOneVersion")]
    [InlineData("One\t./One.csproj\tOneVersion")]
    [InlineData("Same\tpackages/one/One.csproj\tOneVersion\nSame\tpackages/two/Two.csproj\tTwoVersion")]
    [InlineData("One\tpackages/shared/One.csproj\tOneVersion\nTwo\tpackages/shared/One.csproj\tTwoVersion")]
    [InlineData("One\tpackages/one/One.csproj\tSharedVersion\nTwo\tpackages/two/Two.csproj\tsharedversion")]
    [InlineData("")]
    public void ConfigCompatibilityPackageInventory_ReadRejectsMalformedRows(string contents)
    {
        using var reader = new StringReader(contents);

        Assert.Throws<InvalidDataException>(() => ConfigCompatibilityPackageInventory.Read(reader));
    }

    [Fact]
    public void ConfigCompatibilityPackageInventory_EmbeddedMatchesTheCheckedInInventoryAndFixturePackages()
    {
        using var reader = File.OpenText(CompatibilityPackageInventory);
        var rows = ConfigCompatibilityPackageInventory.Read(reader);
        var embedded = ConfigCompatibilityPackageInventory.Embedded;

        Assert.Equal<ConfigCompatibilityPackage>(rows, embedded);
        foreach (var family in new[] { PathPolicyFixturePackages.ConfigCandidate, PathPolicyFixturePackages.ConfigHistorical })
        {
            Assert.Equal(rows.Select(package => (package.Id, package.ProjectPath)),
                PathPolicyFixtureFeed.GetPackagesToPack(family));
        }
    }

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
        WriteFile(snapshot, fixture + "PreviousConsumer.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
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
        foreach (var (id, projectPath) in PathPolicyFixtureFeed.GetPackagesToPack(family))
        {
            var packageProject = $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <PackageId>{id}</PackageId>
                  </PropertyGroup>
                </Project>
                """;
            WriteFile(root, projectPath, packageProject);
        }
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

    [Theory]
    [InlineData("candidate-bootstrap/CandidateBootstrap.csproj", CandidatePackageVersion)]
    [InlineData("previous-consumer/PreviousConsumer.csproj", PreviousPackageVersion)]
    [InlineData("previous-provider-plugin/PreviousProviderPlugin.csproj", PreviousPackageVersion)]
    public async Task LoadAsync_UsesVerifiedPackageInputsForCompatibilityCompilerCapture(string fixtureProject, string version)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        var packageInputs = TestPathUtils.PathUnder(scratch.Root, "inputs");
        WriteCompatibilityPackages(packageInputs);
        var inputs = PathPolicyCompatibilityInputs.Load(packageInputs, CompatibilitySnapshot, "Release", CompatibilityPackageInventory);
        var project = "tests/config-key-compatibility/" + fixtureProject;
        Assert.True(PathPolicyCompatibilityInputs.AppliesTo(project));
        var fixture = project[..project.LastIndexOf('/')];
        var source = fixture + "/Input.cs";
        var lockFile = fixture + "/packages.lock.json";
        var condition = version == CandidatePackageVersion
            ? $"""
                '$(AppSurfaceCorePackageVersion)' != '[{version}]'
                    Or '$(AppSurfaceConfigPackageVersion)' != '$(AppSurfaceCorePackageVersion)'
                    Or '$(AppSurfaceLocalSecretsPackageVersion)' != '$(AppSurfaceCorePackageVersion)'
                    Or '$(AppSurfaceGooglePackageVersion)' != '$(AppSurfaceCorePackageVersion)'
                """
            : $"'$(AppSurfacePackageVersion)' != '[{version}]'";
        WriteFile(snapshot, project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
              </PropertyGroup>
              <Target Name="RequireCoherentCompilerReferences" BeforeTargets="CoreCompile">
                <Error Condition="{condition}"
                  Text="Compatibility compiler acquisition needs one exact package set." />
                <Error Condition="'$(RestoreConfigFile)' == '' Or '$(RestorePackagesPath)' == ''"
                  Text="Compatibility compiler acquisition needs an isolated restore." />
                <Error Condition="'$(NuGetLockFilePath)' == '' Or '$(RestoreLockedMode)' != 'false'"
                  Text="Compatibility compiler acquisition needs a fresh lock path." />
              </Target>
            </Project>
            """);
        const string authoredLock = """{"version":1,"dependencies":{"net10.0":{}}}""";
        WriteFile(snapshot, lockFile, authoredLock);
        WriteFile(snapshot, source, "public sealed class BootstrapCompilerInput { }");

        var resolvedProjects = new List<string>();
        var settings = new PathPolicyProjectSettings(restoreArguments: (owner, _) =>
        {
            resolvedProjects.Add(owner);
            return Task.FromResult<IReadOnlyList<string>?>(inputs.GetRestoreArguments(owner));
        });
        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, [source],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None, projectSettings: settings));

        Assert.Equal(source, context.Path);
        Assert.Equal("BootstrapCompilerInput", GetDeclaredTypeName(context));
        Assert.Equal(project, Assert.Single(resolvedProjects));
        Assert.Equal(authoredLock, File.ReadAllText(TestPathUtils.PathUnder(snapshot, lockFile.Split('/'))));
        Assert.True(File.Exists(TestPathUtils.PathUnder(packageInputs, Path.GetFileNameWithoutExtension(project) + ".packages.lock.json")));
    }

    [Theory]
    [InlineData("tests/fixtures/docs-concept-consumer/DocsConceptConsumer.csproj")]
    [InlineData("tests/fixtures/docs-native-consumer/Direct/DocsNativeDirect.csproj")]
    [InlineData("tests/unmapped/Consumer.csproj")]
    public void CompatibilityInputs_RejectsDocsAndUnmappedProjects(string project)
    {
        using var scratch = new ScratchDirectory();
        WriteCompatibilityPackages(scratch.Root);
        var inputs = PathPolicyCompatibilityInputs.Load(scratch.Root, CompatibilitySnapshot, "Release", CompatibilityPackageInventory);

        Assert.False(PathPolicyCompatibilityInputs.AppliesTo(project));
        Assert.Throws<ArgumentException>(() => inputs.GetRestoreArguments(project));
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("missing")]
    [InlineData("altered")]
    [InlineData("mixed")]
    [InlineData("reduced-manifest")]
    [InlineData("configuration")]
    public void CompatibilityInputs_RejectsAnUnverifiedPackageFamily(string change)
    {
        using var scratch = new ScratchDirectory();
        WriteCompatibilityPackages(scratch.Root);
        var fileName = $"ForgeTrust.AppSurface.Config.{PreviousPackageVersion}.nupkg";
        var previous = TestPathUtils.PathUnder(scratch.Root, "previous", fileName);
        switch (change)
        {
            case "missing":
                File.Delete(previous);
                break;
            case "altered":
                File.AppendAllText(previous, "changed");
                break;
            case "mixed":
                File.Move(previous, TestPathUtils.PathUnder(scratch.Root, "previous",
                    $"ForgeTrust.AppSurface.Config.{CandidatePackageVersion}.nupkg"));
                break;
            case "reduced-manifest":
                File.Delete(previous);
                File.Delete(TestPathUtils.PathUnder(scratch.Root, "candidate",
                    $"ForgeTrust.AppSurface.Config.{CandidatePackageVersion}.nupkg"));
                var manifest = TestPathUtils.PathUnder(scratch.Root, "packages.tsv");
                var rows = File.ReadAllLines(manifest)
                    .Where(row => !row.Contains("\tForgeTrust.AppSurface.Config\t", StringComparison.Ordinal));
                File.WriteAllLines(manifest, rows);
                break;
        }
        var snapshot = change == "snapshot" ? new string('b', 40) : CompatibilitySnapshot;

        var configuration = change == "configuration" ? "Debug" : "Release";
        Assert.Throws<InvalidDataException>(() =>
            PathPolicyCompatibilityInputs.Load(scratch.Root, snapshot, configuration, CompatibilityPackageInventory));
    }

    private const string CompatibilitySnapshot = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PreviousPackageVersion = "1.0.0-historical";
    private const string CandidatePackageVersion = "2.0.0-candidate";
    private static string CompatibilityPackageInventory => TestPathUtils.PathUnder(
        FindRepositoryRoot(), "tests", "config-key-compatibility", "package-family.tsv");

    private static void WriteCompatibilityPackages(string root, string configuration = "Release")
    {
        var rows = new List<string>
        {
            $"2\t{CompatibilitySnapshot}\t{new string('c', 40)}\t{configuration}\t{PreviousPackageVersion}\t{CandidatePackageVersion}",
        };
        var packageIds = File.ReadAllLines(CompatibilityPackageInventory).Select(row => row.Split('\t')[0]).ToArray();
        foreach (var (family, version) in new[] { ("previous", PreviousPackageVersion), ("candidate", CandidatePackageVersion) })
        {
            foreach (var id in packageIds)
            {
                var package = $"{family}/{id}.{version}.nupkg";
                WriteFile(root, package, package);
                var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(TestPathUtils.PathUnder(root, package))));
                rows.Add($"{family}\t{id}\t{hash}");
            }
        }
        File.WriteAllLines(TestPathUtils.PathUnder(root, "packages.tsv"), rows);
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

        WriteFile(snapshot, project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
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

        var logs = TestPathUtils.PathUnder(compilerScratch, "path-policy-logs");
        Directory.Delete(logs, recursive: true);
        var warmedContexts = await PathPolicyCompilation.LoadAsync(snapshot, [], TestDotnetHost.ResolveExisting(),
            compilerScratch, CancellationToken.None, expandOwners: expandedOwners);

        Assert.Equal(contexts.Select(context => (context.Path, context.Owner)),
            warmedContexts.Select(context => (context.Path, context.Owner)));
        Assert.True(File.Exists(TestPathUtils.PathUnder(snapshot, "Consumer", "packages.lock.json")));
        Assert.NotEmpty(Directory.EnumerateFiles(logs, "*-capture.log"));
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
        WriteFile(snapshot, consumer + "/Packaged.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
              </PropertyGroup>
              <Target Name="RequireAuthoredLock" BeforeTargets="CoreCompile">
                <Error Condition="'$(RestoreLockedMode)' != 'true'"
                  Text="The default restore must retain the authored lock." />
              </Target>
            </Project>
            """);
        WriteFile(snapshot, consumer + "/packages.lock.json", """{"version":1,"dependencies":{"net10.0":{}}}""");
        WriteFile(snapshot, source, """
            #if REPOSITORY_ONLY
            #error Repository props do not describe an external package consumer.
            #endif
            public sealed class ExternalConsumer { }
            """);

        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, [source],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None,
            projectSettings: new PathPolicyProjectSettings(restoreArguments: (_, _) =>
                Task.FromResult<IReadOnlyList<string>?>(null))));

        Assert.Equal("ExternalConsumer", GetDeclaredTypeName(context));
        Assert.Equal(new PathPolicyOwner(consumer + "/Packaged.csproj", "net10.0", "Release"), context.Owner);
    }

    [Fact]
    public async Task LoadAsync_UsesPinnedPackagesInTheStandaloneFileBasedConsoleSample()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string source = "examples/file-based-console/Program.cs";
        WriteFile(snapshot, "Directory.Packages.props", """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup><PackageVersion Include="CliWrap" Version="3.10.1" /></ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, source, """
            #:property TargetFramework=net10.0
            #:property PublishAot=false
            #:package CliWrap@3.10.1

            System.Console.WriteLine(typeof(CliWrap.Command).FullName);
            """);

        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, [source],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Equal(source, context.Path);
        Assert.Equal("CliWrap", context.Model.Compilation.GetTypeByMetadataName("CliWrap.Command")?.ContainingAssembly.Name);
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
    public async Task LoadAsync_CompilesDeclaredStagedSourcesIndependentlyWithSharedSeedReceipt()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");
        const string replay = "tests/keycloak-identity-feasibility";
        const string project = replay + "/PathPolicyReplayFixtures.csproj";
        const string seedReceipt = replay + "/SeedReceipt.cs";
        const string lifecycleSource = replay + "/lifecycle-probe/Program.cs";
        const string renamedProbeSource = replay + "/renamed-probe/Program.cs";

        WriteFile(snapshot, project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                <ImplicitUsings>disable</ImplicitUsings>
                <GenerateAssemblyInfo>false</GenerateAssemblyInfo>
                <GenerateTargetFrameworkAttribute>false</GenerateTargetFrameworkAttribute>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="SeedReceipt.cs" />
                <PathPolicyStagedSource Include="lifecycle-probe/Program.cs" />
                <PathPolicyStagedSource Include="renamed-probe/Program.cs" AssemblyName="NonFriendProbe" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, seedReceipt, """
            namespace PathPolicyReplay;
            internal static class SeedReceipt
            {
                internal const string Root = "seed";
            }
            """);
        WriteFile(snapshot, lifecycleSource, """
            using System;
            using System.IO;
            using PathPolicyReplay;

            Console.WriteLine(Path.Combine(SeedReceipt.Root, "lifecycle"));
            """);
        WriteFile(snapshot, renamedProbeSource, """
            using System;
            using System.IO;
            using PathPolicyReplay;

            Console.WriteLine(Path.Combine(SeedReceipt.Root, "renamed"));
            """);

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, [lifecycleSource, renamedProbeSource],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None);

        Assert.Equal([lifecycleSource, renamedProbeSource], contexts.Select(context => context.Path));
        var lifecycleContext = Assert.Single(contexts, context => context.Path == lifecycleSource);
        var renamedProbeContext = Assert.Single(contexts, context => context.Path == renamedProbeSource);
        var lifecycleDirectory = replay + "/lifecycle-probe";
        var renamedProbeDirectory = replay + "/renamed-probe";
        Assert.Equal(new PathPolicyOwner(project, "net10.0", "Release", lifecycleDirectory), lifecycleContext.Owner);
        Assert.Equal(new PathPolicyOwner(project, "net10.0", "Release", renamedProbeDirectory), renamedProbeContext.Owner);
        Assert.Equal("PathPolicyReplayFixtures", lifecycleContext.Model.Compilation.AssemblyName);
        Assert.Equal("NonFriendProbe", renamedProbeContext.Model.Compilation.AssemblyName);

        var seedReceiptFullPath = TestPathUtils.PathUnder(snapshot, replay.Split('/').Append("SeedReceipt.cs").ToArray());
        var lifecycleSourceFullPath = TestPathUtils.PathUnder(snapshot, lifecycleSource.Split('/'));
        var renamedProbeFullPath = TestPathUtils.PathUnder(snapshot, renamedProbeSource.Split('/'));
        string[] AuthoredFixtureInputs(PathPolicySourceContext context) => context.Model.Compilation.SyntaxTrees
            .Select(tree => tree.FilePath)
            .Where(path => path == seedReceiptFullPath || path == lifecycleSourceFullPath || path == renamedProbeFullPath)
            .Select(path => Path.GetRelativePath(snapshot, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { seedReceipt, lifecycleSource }.Order(StringComparer.Ordinal), AuthoredFixtureInputs(lifecycleContext));
        Assert.Equal(new[] { seedReceipt, renamedProbeSource }.Order(StringComparer.Ordinal), AuthoredFixtureInputs(renamedProbeContext));

        foreach (var context in contexts)
        {
            var finding = Assert.Single(PathPolicyRules.Scan(context.Model, CancellationToken.None));
            Assert.Equal("Path.Combine", finding.Rule);
            Assert.Contains("System.IO.Path.Combine", finding.Binding, StringComparison.Ordinal);
        }

        var expanded = await PathPolicyCompilation.LoadAsync(snapshot, [], TestDotnetHost.ResolveExisting(),
            compilerScratch, CancellationToken.None, expandOwners: [project]);
        Assert.Equal(new[] { seedReceipt, lifecycleSource, renamedProbeSource }.Order(StringComparer.Ordinal),
            expanded.Select(context => context.Path));
        Assert.All(expanded, context => Assert.True(context.ExpandedOwner));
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
        WriteFile(snapshot, docs + "/ForgeTrust.AppSurface.Docs.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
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
