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
    [Theory]
    [InlineData("tests/config-key-compatibility/candidate-bootstrap/CandidateBootstrap.csproj", "ConfigCandidate", true)]
    [InlineData("tests/config-key-compatibility/previous-consumer/PreviousConsumer.csproj", "ConfigHistorical", true)]
    [InlineData("tests/config-key-compatibility/previous-provider-plugin/PreviousProviderPlugin.csproj", "ConfigHistorical", true)]
    [InlineData("tests/fixtures/docs-concept-consumer/DocsConceptConsumer.csproj", "DocsCandidate", false)]
    [InlineData("tests/fixtures/docs-native-consumer/Bridge/DocsNativeBridge.csproj", "DocsCandidate", false)]
    [InlineData("tests/fixtures/docs-native-consumer/Direct/DocsNativeDirect.csproj", "DocsCandidate", false)]
    [InlineData("tests/fixtures/docs-native-consumer/Transitive/DocsNativeTransitive.csproj", "DocsCandidate", false)]
    [InlineData("examples/appsurface-likec4-package-consumer/Consumer.csproj", "DocsLikeC4Candidate", false)]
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
    [InlineData("Example.Same\tpackages/one/One.csproj\tOneVersion\nexample.same\tpackages/two/Two.csproj\tTwoVersion")]
    [InlineData("One\tpackages/shared/One.csproj\tOneVersion\nTwo\tpackages/shared/One.csproj\tTwoVersion")]
    [InlineData("One\tpackages/one/One.csproj\tSharedVersion\nTwo\tpackages/two/Two.csproj\tsharedversion")]
    [InlineData("")]
    public void ConfigCompatibilityPackageInventory_ReadRejectsMalformedRows(string contents)
    {
        using var reader = new StringReader(contents);

        Assert.Throws<InvalidDataException>(() => ConfigCompatibilityPackageInventory.Read(reader));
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
    public async Task DocsFixtureFeed_RejectsFailedOrMissingSourceBuiltPackages(string project, string diagnostic)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
        WriteFile(snapshot, "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", project);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyFixtureFeed.PrepareDocsAsync(snapshot, compilerScratch, TestDotnetHost.ResolveExisting(),
                "Release", CancellationToken.None));

        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        Assert.Contains("ForgeTrust.AppSurface.Core", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("candidate-bootstrap/CandidateBootstrap.csproj")]
    [InlineData("previous-consumer/PreviousConsumer.csproj")]
    [InlineData("previous-provider-plugin/PreviousProviderPlugin.csproj")]
    public async Task LoadAsync_RejectsConfigFixturesWithoutVerifiedInputs(string fixtureProject)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
        var project = "tests/config-key-compatibility/" + fixtureProject;
        var source = project[..project.LastIndexOf('/')] + "/Fixture.cs";
        WriteFile(snapshot, project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, source, "public sealed class Fixture { }");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PathPolicyCompilation.LoadAsync(
            snapshot, [source], TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Contains("requires verified compatibility package inputs", error.Message, StringComparison.Ordinal);
        Assert.Contains(project, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectSettings_RoutesOnlyConfigFixturesToTheLazyCompatibilityProvider()
    {
        using var scratch = new ScratchDirectory();
        WriteCompatibilityPackages(scratch.Root);
        var inputs = PathPolicyCompatibilityInputs.Load(scratch.Root, CompatibilitySnapshot, "Release", CompatibilityPackageInventory);
        var preparations = 0;
        var preparation = new TaskCompletionSource<PathPolicyCompatibilityInputs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new PathPolicyProjectSettings(compatibilityInputs: _ =>
        {
            Interlocked.Increment(ref preparations);
            return preparation.Task;
        });
        const string candidate = "tests/config-key-compatibility/candidate-bootstrap/CandidateBootstrap.csproj";
        const string previous = "tests/config-key-compatibility/previous-consumer/PreviousConsumer.csproj";
        const string plugin = "tests/config-key-compatibility/previous-provider-plugin/PreviousProviderPlugin.csproj";

        var unmapped = await settings.ResolveCompilerInputsAsync("tests/unmapped/Consumer.csproj",
            UnexpectedDocsPreparation, CancellationToken.None);
        Assert.Null(unmapped.RestoreArguments);
        Assert.Null(unmapped.DocsOverlayArgument);
        Assert.Equal(0, preparations);

        var pending = new[] { candidate, previous, plugin }.Select(project =>
            settings.ResolveCompilerInputsAsync(project, UnexpectedDocsPreparation, CancellationToken.None)).ToArray();
        Assert.Equal(1, preparations);
        preparation.SetResult(inputs);
        var arguments = await Task.WhenAll(pending);

        Assert.Equal(1, preparations);
        var candidateArguments = Assert.IsAssignableFrom<IReadOnlyList<string>>(arguments[0].RestoreArguments);
        Assert.Contains("-p:RestoreConfigFile=" + TestPathUtils.PathUnder(scratch.Root, "candidate.NuGet.Config"), candidateArguments);
        Assert.Contains($"-p:AppSurfaceConfigPackageVersion=[{CandidatePackageVersion}]", candidateArguments);
        foreach (var result in arguments.Skip(1))
        {
            var historicalArguments = Assert.IsAssignableFrom<IReadOnlyList<string>>(result.RestoreArguments);
            Assert.Contains("-p:RestoreConfigFile=" + TestPathUtils.PathUnder(scratch.Root, "previous.NuGet.Config"), historicalArguments);
            Assert.Contains($"-p:AppSurfacePackageVersion=[{PreviousPackageVersion}]", historicalArguments);
        }
        Assert.All(arguments, result => Assert.Null(result.DocsOverlayArgument));

        var otherPreparations = 0;
        var otherSettings = new PathPolicyProjectSettings(compatibilityInputs: _ =>
        {
            otherPreparations++;
            return Task.FromResult(inputs);
        });
        Assert.NotNull((await otherSettings.ResolveCompilerInputsAsync(candidate, UnexpectedDocsPreparation,
            CancellationToken.None)).RestoreArguments);
        Assert.Equal(1, otherPreparations);
    }

    [Fact]
    public async Task ProjectSettings_PropagatesCompatibilityPreparationCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var settings = new PathPolicyProjectSettings(compatibilityInputs: token =>
        {
            Assert.Equal(cancellation.Token, token);
            cancellation.Cancel();
            return Task.FromCanceled<PathPolicyCompatibilityInputs>(token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => settings.ResolveCompilerInputsAsync(
            "tests/config-key-compatibility/candidate-bootstrap/CandidateBootstrap.csproj", UnexpectedDocsPreparation,
            cancellation.Token));
    }

    [Fact]
    public async Task ProjectSettings_PropagatesCompatibilityPreparationFailure()
    {
        var failure = new InvalidDataException("Compatibility inputs failed verification.");
        var settings = new PathPolicyProjectSettings(compatibilityInputs: _ =>
            Task.FromException<PathPolicyCompatibilityInputs>(failure));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => settings.ResolveCompilerInputsAsync(
            "tests/config-key-compatibility/candidate-bootstrap/CandidateBootstrap.csproj", UnexpectedDocsPreparation,
            CancellationToken.None));
        Assert.Same(failure, error);
    }

    [Fact]
    public async Task LoadAsync_UsesDocsOverlayForDiscoveryAndCompilerCapture()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
        const string project = "tests/fixtures/docs-concept-consumer/DocsConceptConsumer.csproj";
        const string source = "tests/fixtures/docs-concept-consumer/Consumer.cs";
        WriteFile(snapshot, project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, source, """
            #if !DOCS_OVERLAY
            #error The Docs overlay must be present during compiler capture.
            #endif
            public sealed class DocsConsumer { }
            """);
        WriteFile(scratch.Root, "Docs.targets", """
            <Project>
              <PropertyGroup><DefineConstants>$(DefineConstants);DOCS_OVERLAY</DefineConstants></PropertyGroup>
              <ItemGroup><Compile Include="$(MSBuildProjectDirectory)/Consumer.cs" /></ItemGroup>
            </Project>
            """);
        var settings = new PathPolicyProjectSettings(docsOverlayPath: TestPathUtils.PathUnder(scratch.Root, "Docs.targets"));

        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, [source],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None,
            options: new PathPolicyCompilationOptions(ProjectSettings: settings)));

        Assert.Equal(project, context.Owner.EntryPath);
        Assert.Equal("DocsConsumer", GetDeclaredTypeName(context));
        var overlay = settings.GetDocsOverlayArgument(project);
        var inputs = await settings.ResolveCompilerInputsAsync(project, UnexpectedDocsPreparation, CancellationToken.None);
        Assert.Equal(overlay, inputs.DocsOverlayArgument);
        Assert.Null(inputs.RestoreArguments);
        Assert.Null(settings.GetDocsOverlayArgument("tests/config-key-compatibility/candidate-bootstrap/CandidateBootstrap.csproj"));
        Assert.Null(settings.GetDocsOverlayArgument("examples/appsurface-likec4-package-consumer/Consumer.csproj"));
        Assert.Null(settings.GetDocsOverlayArgument("tests/unmapped/Consumer.csproj"));
    }

    private static Task<PathPolicyFixtureFeed> UnexpectedDocsPreparation(CancellationToken _) =>
        throw new InvalidOperationException("The Docs feed should not be prepared for this project.");

    [Fact]
    public async Task LoadAsync_ResolvesDocsConsumerPackagesThroughATransitiveProjectReference()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
        WriteDocsPackageProjects(snapshot);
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
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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

    [Fact]
    public async Task LoadAsync_BindsTheLikeC4FixtureToTheSourceBuiltPackage()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
        WriteDocsPackageProjects(snapshot, includeLikeC4: true);
        WriteFile(snapshot, "Web/ForgeTrust.AppSurface.Docs.LikeC4/LikeC4FixtureApi.cs",
            "public sealed class LikeC4FixtureApi { }");
        WriteFile(snapshot, "Directory.Packages.props",
            "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup></Project>");
        const string fixture = "examples/appsurface-likec4-package-consumer/";
        WriteFile(snapshot, fixture + "Consumer.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="ForgeTrust.AppSurface.Docs.LikeC4" Version="[$(AppSurfacePackageVersion)]" />
              </ItemGroup>
              <Target Name="VerifyCompileOnlyCapture" BeforeTargets="CoreCompile">
                <Error Condition="'$(AppSurfaceDocsLikeC4Enabled)' != 'false'" Text="The C# compiler capture must not generate viewer assets." />
              </Target>
            </Project>
            """);
        const string consumer = fixture + "Fixture.cs";
        WriteFile(snapshot, consumer, "public sealed class Consumer { public LikeC4FixtureApi Value { get; } = new(); }");

        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, [consumer],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Equal(fixture + "Consumer.csproj", context.Owner.EntryPath);
        var api = Assert.IsAssignableFrom<Microsoft.CodeAnalysis.INamedTypeSymbol>(
            context.Model.Compilation.GetTypeByMetadataName("LikeC4FixtureApi"));
        Assert.Equal("ForgeTrust.AppSurface.Docs.LikeC4", api.ContainingAssembly.Name);
    }

    private static void WriteDocsPackageProjects(string root, bool includeLikeC4 = false)
    {
        foreach (var (id, projectPath) in PathPolicyFixtureFeed.GetDocsPackagesToPack(includeLikeC4))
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
        var snapshot = Directory.CreateDirectory(scratch.Snapshot).FullName;
        var compilerScratch = scratch.Compiler;

        var error = await Assert.ThrowsAsync<ArgumentException>(() => PathPolicyCompilation.LoadAsync(
            snapshot, [sourcePath], TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_DistinguishesAbsentAndUnownedSourcesDuringCompilerDiscovery()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
        var packageInputs = TestPathUtils.PathUnder(scratch.Root, "inputs");
        var isCandidate = version == CandidatePackageVersion;
        var typeName = isCandidate ? "CandidateConfig" : "HistoricalConfig";
        var configPackage = await PackConfigCompilerFixtureAsync(TestPathUtils.PathUnder(scratch.Root, "package"), version, typeName);
        WriteCompatibilityPackages(packageInputs, configPackage: configPackage);
        var inputs = PathPolicyCompatibilityInputs.Load(packageInputs, CompatibilitySnapshot, "Release", CompatibilityPackageInventory);
        var project = "tests/config-key-compatibility/" + fixtureProject;
        Assert.True(PathPolicyCompatibilityInputs.AppliesTo(project));
        var fixture = project[..project.LastIndexOf('/')];
        var source = fixture + "/Input.cs";
        var lockFile = fixture + "/packages.lock.json";
        using var inventoryReader = File.OpenText(CompatibilityPackageInventory);
        var inventory = ConfigCompatibilityPackageInventory.Read(inventoryReader);
        var versionProperty = isCandidate
            ? inventory.Single(package => package.Id == "ForgeTrust.AppSurface.Config").VersionProperty
            : "AppSurfacePackageVersion";
        var condition = isCandidate
            ? string.Join(" Or ", inventory.Select(package => $"'$({package.VersionProperty})' != '[{version}]'"))
            : $"'$(AppSurfacePackageVersion)' != '[{version}]'";
        WriteFile(snapshot, project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="ForgeTrust.AppSurface.Config" Version="$({versionProperty})" />
              </ItemGroup>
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
        WriteFile(snapshot, source, $"public sealed class BootstrapCompilerInput {{ public {typeName} Config {{ get; }} = new(); }}");

        var preparations = 0;
        var settings = new PathPolicyProjectSettings(compatibilityInputs: _ =>
        {
            preparations++;
            return Task.FromResult(inputs);
        });
        var progress = new List<string>();
        var context = Assert.Single(await PathPolicyCompilation.LoadAsync(snapshot, [source],
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None,
            options: new PathPolicyCompilationOptions(ProjectSettings: settings, ReportProgress: progress.Add)));

        Assert.Equal(source, context.Path);
        Assert.Equal("BootstrapCompilerInput", GetDeclaredTypeName(context));
        Assert.Equal("ForgeTrust.AppSurface.Config",
            Assert.IsAssignableFrom<Microsoft.CodeAnalysis.INamedTypeSymbol>(
                context.Model.Compilation.GetTypeByMetadataName(typeName)).ContainingAssembly.Name);
        Assert.Equal(project, context.Owner.EntryPath);
        Assert.Equal(1, preparations);
        Assert.Contains("checking fixture and fallback source ownership", progress);
        Assert.Contains("captured project context 1", progress);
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

    [Theory]
    [InlineData("missing", "missing or invalid")]
    [InlineData("oversized", "missing or invalid")]
    [InlineData("duplicate", "invalid package record")]
    [InlineData("unknown-family", "invalid package record")]
    [InlineData("unknown-package", "invalid package record")]
    [InlineData("missing-column", "invalid package record")]
    [InlineData("short-hash", "invalid package record")]
    [InlineData("invalid-hash", "invalid package record")]
    public void CompatibilityInputs_RejectsInvalidManifestBeforePublishingRestoreConfiguration(string change, string message)
    {
        using var scratch = new ScratchDirectory();
        WriteCompatibilityPackages(scratch.Root);
        var manifest = TestPathUtils.PathUnder(scratch.Root, "packages.tsv");
        var rows = File.ReadAllLines(manifest);
        switch (change)
        {
            case "missing":
                File.Delete(manifest);
                break;
            case "oversized":
                File.WriteAllText(manifest, new string('x', 16 * 1024 + 1));
                break;
            case "duplicate":
                rows[2] = rows[1];
                File.WriteAllLines(manifest, rows);
                break;
            case "unknown-family":
                rows[1] = rows[1].Replace("previous\t", "untrusted\t", StringComparison.Ordinal);
                File.WriteAllLines(manifest, rows);
                break;
            case "unknown-package":
            case "missing-column":
            case "short-hash":
            case "invalid-hash":
                var fields = rows[1].Split('\t');
                if (change == "unknown-package")
                    fields[1] = "Unlisted.Package";
                else if (change == "short-hash")
                    fields[2] = "1234";
                else if (change == "invalid-hash")
                    fields[2] = new string('z', 64);
                rows[1] = string.Join('\t', change == "missing-column" ? fields[..2] : fields);
                File.WriteAllLines(manifest, rows);
                break;
        }

        var error = Assert.Throws<InvalidDataException>(() =>
            PathPolicyCompatibilityInputs.Load(scratch.Root, CompatibilitySnapshot, "Release", CompatibilityPackageInventory));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(TestPathUtils.PathUnder(scratch.Root, "previous.NuGet.Config")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(scratch.Root, "candidate.NuGet.Config")));
    }

    [Theory]
    [InlineData(0, "1")]
    [InlineData(1, "not-a-commit")]
    [InlineData(2, "not-a-commit")]
    [InlineData(4, "")]
    [InlineData(4, "1.0.0/other")]
    [InlineData(5, "1.0.0-historical")]
    public void CompatibilityInputs_RejectsInvalidSnapshotOrVersionHeader(int column, string value)
    {
        using var scratch = new ScratchDirectory();
        WriteCompatibilityPackages(scratch.Root);
        var manifest = TestPathUtils.PathUnder(scratch.Root, "packages.tsv");
        var rows = File.ReadAllLines(manifest);
        var header = rows[0].Split('\t');
        header[column] = value;
        rows[0] = string.Join('\t', header);
        File.WriteAllLines(manifest, rows);

        var snapshot = column == 1 ? value : CompatibilitySnapshot;
        var error = Assert.Throws<InvalidDataException>(() =>
            PathPolicyCompatibilityInputs.Load(scratch.Root, snapshot, "Release", CompatibilityPackageInventory));
        Assert.Contains("does not describe this snapshot and configuration", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(TestPathUtils.PathUnder(scratch.Root, "previous.NuGet.Config")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(scratch.Root, "candidate.NuGet.Config")));
    }

    [Theory]
    [InlineData("error fixture preparation failed", "error fixture preparation failed")]
    [InlineData("The pinned source is unavailable", "The pinned source is unavailable")]
    [InlineData("fixture failed", "See the package preparation diagnostics.")]
    public async Task CompatibilityInputs_ReportsPreparationFailureWithoutPublishingRestoreConfiguration(
        string output, string diagnostic)
    {
        if (OperatingSystem.IsWindows())
        {
            // The compatibility preparation runner uses Bash on Unix.
            return;
        }

        using var scratch = new ScratchDirectory();
        Directory.CreateDirectory(scratch.Compiler);
        WriteFile(scratch.Snapshot, "scripts/verify-config-compatibility.sh", $"printf '%s\\n' '{output}'\nexit 23\n");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompatibilityInputs.PrepareAsync(scratch.Root, scratch.Snapshot, CompatibilitySnapshot,
                "Release", scratch.Compiler, TestDotnetHost.ResolveExisting(), CancellationToken.None));

        Assert.Contains($"Release compatibility packages for '{CompatibilitySnapshot}' (exit 23)", error.Message, StringComparison.Ordinal);
        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        var feed = TestPathUtils.PathUnder(scratch.Compiler, "compatibility-inputs");
        Assert.False(File.Exists(TestPathUtils.PathUnder(feed, "previous.NuGet.Config")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(feed, "candidate.NuGet.Config")));
    }

    private const string CompatibilitySnapshot = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PreviousPackageVersion = "1.0.0-historical";
    private const string CandidatePackageVersion = "2.0.0-candidate";
    private static string CompatibilityPackageInventory => TestPathUtils.PathUnder(
        FindRepositoryRoot(), "tests", "config-key-compatibility", "package-family.tsv");

    private static async Task<string> PackConfigCompilerFixtureAsync(string root, string version, string typeName)
    {
        const string packageId = "ForgeTrust.AppSurface.Config";
        const string project = packageId + ".csproj";
        WriteFile(root, project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteFile(root, "Config.cs", $"public sealed class {typeName} {{ }}");
        WriteFile(root, "NuGet.Config", "<configuration><packageSources><clear /></packageSources></configuration>");
        var feed = TestPathUtils.PathUnder(root, "feed");
        var result = await new EvidenceCommandRunner().RunAsync(
            new EvidenceCommandRequest(TestDotnetHost.ResolveExisting(),
                ["pack", project, "--configuration", "Release", "--output", feed, $"-p:PackageVersion={version}"],
                root, TimeSpan.FromMinutes(2)));
        Assert.True(result.ExitCode == 0 && !result.OutputTruncated, result.StandardOutput + result.StandardError);
        return TestPathUtils.PathUnder(feed, $"{packageId}.{version}.nupkg");
    }

    private static void WriteCompatibilityPackages(string root, string configuration = "Release", string? configPackage = null)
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
                var path = TestPathUtils.PathUnder(root, package);
                if (configPackage is not null && Path.GetFileName(path) == Path.GetFileName(configPackage))
                    File.Copy(configPackage, path, overwrite: true);
                var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
                rows.Add($"{family}\t{id}\t{hash}");
            }
        }
        File.WriteAllLines(TestPathUtils.PathUnder(root, "packages.tsv"), rows);
    }

    [Fact]
    public async Task LoadAsync_RejectsAnAbsentSnapshotAndSkipsAnAbsentExpandedOwner()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
        var dotnet = TestDotnetHost.ResolveExisting();
        var expanded = new[] { "Scripts/Removed.cs", "Projects/Removed.csproj" };

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, [], dotnet, compilerScratch, CancellationToken.None,
                options: new PathPolicyCompilationOptions(ExpandOwners: expanded)));
        Directory.CreateDirectory(snapshot);

        var contexts = await PathPolicyCompilation.LoadAsync(snapshot, [], dotnet, compilerScratch,
            CancellationToken.None, options: new PathPolicyCompilationOptions(ExpandOwners: expanded));

        Assert.Empty(contexts);
    }

    [Fact]
    public async Task LoadAsync_DistinguishesSdkEvaluationFromCompileFailures()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
        const string script = "Scripts/Broken.cs";
        WriteFile(snapshot, script, $"""
            {directive}
            global::System.Console.WriteLine(UnknownVariable);
            """);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompilation.LoadAsync(snapshot, [], TestDotnetHost.ResolveExisting(), compilerScratch,
                CancellationToken.None,
                options: new PathPolicyCompilationOptions(ExpandOwners: [script])));

        Assert.Contains($"{stage} failed for 'Scripts/Broken.cs'", error.Message, StringComparison.Ordinal);
        Assert.Contains(diagnostic, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LoadAsync_RejectsBuildTargetsThatDoNotProduceCSharpCompilerArguments()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
            compilerScratch, CancellationToken.None,
            options: new PathPolicyCompilationOptions(ExpandOwners: [project]));

        var context = Assert.Single(contexts);
        Assert.Equal(source, context.Path);
        Assert.True(context.ExpandedOwner);
        Assert.Equal("LateCompilerInput", GetDeclaredTypeName(context));
    }

    [Fact]
    public async Task LoadAsync_FindsDirectSourceAddedBeforeCoreCompile()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;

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
            compilerScratch, CancellationToken.None,
            options: new PathPolicyCompilationOptions(ExpandOwners: expandedOwners));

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
        var progress = new List<string>();
        var warmedContexts = await PathPolicyCompilation.LoadAsync(snapshot, [], TestDotnetHost.ResolveExisting(),
            compilerScratch, CancellationToken.None,
            options: new PathPolicyCompilationOptions(
                ExpandOwners: expandedOwners,
                ReportProgress: progress.Add));

        Assert.Equal(contexts.Select(context => (context.Path, context.Owner)),
            warmedContexts.Select(context => (context.Path, context.Owner)));
        Assert.True(File.Exists(TestPathUtils.PathUnder(snapshot, "Consumer", "packages.lock.json")));
        Assert.NotEmpty(Directory.EnumerateFiles(logs, "*-capture.log"));
        Assert.Contains("retrying compiler capture with incremental outputs disabled", progress);
    }

    [Fact]
    public async Task LoadAsync_UsesAuthoredConsumerSettingsWithoutRepositoryDirectoryBuildImports()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
            TestDotnetHost.ResolveExisting(), compilerScratch, CancellationToken.None));

        Assert.Equal("ExternalConsumer", GetDeclaredTypeName(context));
        Assert.Equal(new PathPolicyOwner(consumer + "/Packaged.csproj", "net10.0", "Release"), context.Owner);
    }

    [Fact]
    public async Task LoadAsync_UsesPinnedPackagesInTheStandaloneFileBasedConsoleSample()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;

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
            compilerScratch, CancellationToken.None,
            options: new PathPolicyCompilationOptions(
                ExpandOwners: ["Scripts/App.cs", "Reference/Reference.csproj"]));

        Assert.Equal(
            ["Reference/ReferenceValue.cs", "Scripts/App.cs", "Scripts/Included/ExplicitSource.cs", "Scripts/Included/Nested/Deeper/GlobbedSource.cs"],
            expanded.Select(context => context.Path));
    }

    [Fact]
    public async Task LoadAsync_AssignsExplicitlyExcludedIssue164FixturesToTheirTestProjectOwners()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
            compilerScratch, CancellationToken.None, options: new PathPolicyCompilationOptions(ExpandOwners: [project]));
        Assert.Equal(new[] { seedReceipt, lifecycleSource, renamedProbeSource }.Order(StringComparer.Ordinal),
            expanded.Select(context => context.Path));
        Assert.All(expanded, context => Assert.True(context.ExpandedOwner));
    }

    [Fact]
    public async Task LoadAsync_ExpandsMappedAndDeclaredFixturesWithTheirCompilerOwner()
    {
        using var scratch = new ScratchDirectory();
        const string docs = "Web/ForgeTrust.AppSurface.Docs.Tests";
        const string project = docs + "/ForgeTrust.AppSurface.Docs.Tests.csproj";
        const string mappedDirectory = docs + "/TestData/Issue164CSharpApi";
        const string mapped = mappedDirectory + "/ApiFixtures.cs";
        const string mappedSibling = mappedDirectory + "/ChildFixtures.cs";
        const string declaredDirectory = docs + "/Staged";
        const string declared = declaredDirectory + "/Program.cs";
        const string primary = docs + "/Primary.cs";
        WriteFile(scratch.Snapshot, project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Primary.cs" />
                <PathPolicyStagedSource Include="Staged/Program.cs" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(scratch.Snapshot, primary, "internal sealed class Primary { }");
        WriteFile(scratch.Snapshot, mapped, "internal sealed class Mapped { }");
        WriteFile(scratch.Snapshot, mappedSibling, "internal sealed class MappedSibling { }");
        WriteFile(scratch.Snapshot, declared, "internal sealed class Declared { }");

        var contexts = await PathPolicyCompilation.LoadAsync(scratch.Snapshot, [], TestDotnetHost.ResolveExisting(),
            scratch.Compiler, CancellationToken.None, options: new PathPolicyCompilationOptions(ExpandOwners: [project]));

        Assert.Equal([primary, declared, mapped, mappedSibling], contexts.Select(context => context.Path));
        Assert.All(contexts, context => Assert.True(context.ExpandedOwner));
        Assert.Equal(new PathPolicyOwner(project, "net10.0", "Release"),
            Assert.Single(contexts, context => context.Path == primary).Owner);
        Assert.Equal(new PathPolicyOwner(project, "net10.0", "Release", declaredDirectory),
            Assert.Single(contexts, context => context.Path == declared).Owner);
        var mappedOwner = new PathPolicyOwner(project, "net10.0", "Release", mappedDirectory);
        Assert.Equal(mappedOwner, Assert.Single(contexts, context => context.Path == mapped).Owner);
        Assert.Equal(mappedOwner, Assert.Single(contexts, context => context.Path == mappedSibling).Owner);
    }

    [Fact]
    public async Task LoadAsync_RejectsAnExplicitFixtureWithAMissingCompilerProject()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;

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
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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
        var snapshot = scratch.Snapshot;
        var compilerScratch = scratch.Compiler;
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

        internal string Snapshot => TestPathUtils.PathUnder(Root, "snapshot");
        internal string Compiler => TestPathUtils.PathUnder(Root, "compiler");

        internal ScratchDirectory()
        {
            Directory.CreateDirectory(Root);
            TestSdkSelection.CopyTo(Root);
        }

        public void Dispose() => NativeEvidenceTestDirectory.Delete(Root);
    }
}
