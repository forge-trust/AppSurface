using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection(AspireTestCollectionOrderer.PathPolicyCompilerContextCollectionName)]
[Trait("TestHost", "path-policy")]
public sealed class PathPolicyCompilerContextTests
{
    private const string MinimalSdkProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
        </Project>
        """;
    private const string NetStandardProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>netstandard2.1</TargetFramework></PropertyGroup>
        </Project>
        """;
    private const string CentralPackageManagementProps = """
        <Project>
          <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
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

    [Theory]
    [InlineData(ConfigCandidateProject, "ConfigCandidate", true)]
    [InlineData(ConfigConsumerProject, "ConfigHistorical", true)]
    [InlineData(ConfigPluginProject, "ConfigHistorical", true)]
    [InlineData("tests/fixtures/docs-concept-consumer/DocsConceptConsumer.csproj", "DocsCandidate", false)]
    [InlineData("tests/fixtures/docs-native-consumer/Bridge/DocsNativeBridge.csproj", "DocsCandidate", false)]
    [InlineData("tests/fixtures/docs-native-consumer/Direct/DocsNativeDirect.csproj", "DocsCandidate", false)]
    [InlineData("tests/fixtures/docs-native-consumer/Transitive/DocsNativeTransitive.csproj", "DocsCandidate", false)]
    [InlineData("examples/appsurface-likec4-package-consumer/Consumer.csproj", "DocsLikeC4Candidate", false)]
    [InlineData("tests/fixtures/docs-native-consumer/Unrelated.csproj", null, false)]
    [InlineData("tests/unmapped/Consumer.csproj", null, false)]
    public void GetPackageFamily_SelectsTheMatchingFixture(string path, string? family, bool usesCompatibilityInputs)
    {
        var selected = PathPolicyFixtureFeed.GetPackageFamily(path);
        Assert.Equal(family, selected?.ToString());
        Assert.Equal(usesCompatibilityInputs ? selected : null, PathPolicyCompatibilityInputs.GetConfigPackageFamily(path));
        Assert.Equal(family is "DocsCandidate" or "DocsLikeC4Candidate", new PathPolicyProjectSettings().RequiresDocsFeed(selected));
        Assert.Equal(family == "DocsLikeC4Candidate", new PathPolicyProjectSettings("overlay.targets").RequiresDocsFeed(selected));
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
        // Fail a later member of a real restore/pack traversal.
        WriteFile(snapshot, "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Auth/ForgeTrust.AppSurface.Auth/ForgeTrust.AppSurface.Auth.csproj", project);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyFixtureFeed.PrepareDocsAsync(snapshot, scratch.CompilerScratch, TestDotnetHost.ResolveExisting(),
                "Release", CancellationToken.None));

        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        Assert.Contains("ForgeTrust.AppSurface.Auth", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("candidate-bootstrap/CandidateBootstrap.csproj")]
    [InlineData("previous-consumer/PreviousConsumer.csproj")]
    [InlineData("previous-provider-plugin/PreviousProviderPlugin.csproj")]
    public async Task LoadAsync_RejectsConfigFixturesWithoutVerifiedInputs(string fixtureProject)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var project = "tests/config-key-compatibility/" + fixtureProject;
        var source = project[..project.LastIndexOf('/')] + "/Fixture.cs";
        WriteFile(snapshot, project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, source, "public sealed class Fixture { }");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PathPolicyCompilation.LoadAsync(
            snapshot, [source], TestDotnetHost.ResolveExisting(), scratch.CompilerScratch, CancellationToken.None));

        Assert.Contains("requires verified compatibility package inputs", error.Message, StringComparison.Ordinal);
        Assert.Contains(project, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectSettings_CopiesHistoricalPackagesOnceAndKeepsTheirLocksWhenALateCandidateBuilds()
    {
        using var scratch = new ScratchDirectory();
        WriteCompatibilityPackages(scratch.Root);
        var inputs = PathPolicyCompatibilityInputs.Load(
            scratch.Root, CompatibilitySnapshot, "Release", CompatibilityPackageInventory);
        var builds = 0;
        var copies = 0;
        var settings = new PathPolicyProjectSettings(compatibilityInputs: _ =>
        {
            builds++;
            return Task.FromResult(inputs);
        }, copyHistorical: () =>
        {
            copies++;
            var copy = inputs.CopyHistoricalTo(scratch.CompilerScratch);
            Assert.Throws<InvalidOperationException>(() => copy.GetRestoreArguments(ConfigCandidateProject));
            return copy;
        });

        await settings.PrepareCompatibilityAsync([ConfigConsumerProject, ConfigPluginProject], CancellationToken.None);
        var previous = await ResolveAsync(ConfigConsumerProject);
        var provider = await ResolveAsync(ConfigPluginProject);
        Assert.Equal(0, builds);
        Assert.Equal(1, copies);
        var root = Assert.Single(Directory.GetDirectories(scratch.CompilerScratch));
        var feed = TestPathUtils.PathUnder(root, "previous");
        Assert.Contains("-p:RestoreConfigFile=" + TestPathUtils.PathUnder(root, "previous.NuGet.Config"), previous);
        Assert.Contains("-p:RestorePackagesPath=" + TestPathUtils.PathUnder(root, "previous-restored"), provider);
        Assert.Contains("-p:NuGetLockFilePath=" + TestPathUtils.PathUnder(root, "PreviousConsumer.packages.lock.json"),
            previous);
        Assert.Contains("-p:NuGetLockFilePath=" + TestPathUtils.PathUnder(root, "PreviousProviderPlugin.packages.lock.json"),
            provider);
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(root, "candidate")));
        foreach (var original in Directory.GetFiles(TestPathUtils.PathUnder(scratch.Root, "previous")))
        {
            var copy = TestPathUtils.PathUnder(feed, Path.GetFileName(original));
            Assert.Equal(File.ReadAllBytes(original), File.ReadAllBytes(copy));
        }

        Assert.Equal(inputs.GetRestoreArguments(ConfigCandidateProject), await ResolveAsync(ConfigCandidateProject));
        Assert.Equal(previous, await ResolveAsync(ConfigConsumerProject));
        Assert.Equal(1, builds);
        Assert.Equal(1, copies);

        async Task<IReadOnlyList<string>> ResolveAsync(string project) =>
            Assert.IsAssignableFrom<IReadOnlyList<string>>((await settings.ResolveCompilerInputsAsync(
                project, UnexpectedDocsPreparation, CancellationToken.None)).RestoreArguments);
    }

    [Theory]
    [InlineData("feed")]
    [InlineData("package")]
    [InlineData("contents")]
    public void CompatibilityInputs_RefusesChangedHistoricalFeedBeforeWritingSourceMap(string changed)
    {
        using var scratch = new ScratchDirectory();
        WriteCompatibilityPackages(scratch.Root);
        var inputs = PathPolicyCompatibilityInputs.Load(
            scratch.Root, CompatibilitySnapshot, "Release", CompatibilityPackageInventory);
        var feed = TestPathUtils.PathUnder(scratch.Root, "previous");
        var package = Directory.GetFiles(feed).First();
        var moved = TestPathUtils.PathUnder(scratch.Root, "moved");
        if (changed == "feed")
            Directory.Move(feed, moved);
        else if (changed == "package")
            File.Move(package, moved);
        else
            File.AppendAllText(package, "changed");

        Assert.Throws<InvalidDataException>(() => inputs.CopyHistoricalTo(scratch.CompilerScratch));
        if (!OperatingSystem.IsWindows() && changed != "contents")
        {
            if (changed == "feed")
                Directory.CreateSymbolicLink(feed, moved);
            else
                File.CreateSymbolicLink(package, moved);
            Assert.Throws<InvalidDataException>(() => inputs.CopyHistoricalTo(scratch.CompilerScratch));
        }

        Assert.Single(Directory.GetFiles(scratch.Root, "previous.NuGet.Config", SearchOption.AllDirectories));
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
        }, copyHistorical: () => throw new InvalidOperationException("Both families are already being built."));

        await settings.PrepareCompatibilityAsync(["tests/unmapped/Consumer.csproj"], CancellationToken.None);
        var unmapped = await settings.ResolveCompilerInputsAsync("tests/unmapped/Consumer.csproj",
            UnexpectedDocsPreparation, CancellationToken.None);
        Assert.Null(unmapped.RestoreArguments);
        Assert.Null(unmapped.DocsOverlayArgument);
        Assert.Equal(0, preparations);

        var early = settings.PrepareCompatibilityAsync(
            ["app/App.csproj", ConfigConsumerProject, ConfigCandidateProject], CancellationToken.None);
        Assert.False(early.IsCompleted);
        Assert.Equal(1, preparations);
        var pending = new[] { ConfigCandidateProject, ConfigConsumerProject, ConfigPluginProject }.Select(project =>
            settings.ResolveCompilerInputsAsync(project, UnexpectedDocsPreparation, CancellationToken.None)).ToArray();
        Assert.Equal(1, preparations);
        preparation.SetResult(inputs);
        await early;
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
        Assert.NotNull((await otherSettings.ResolveCompilerInputsAsync(ConfigCandidateProject, UnexpectedDocsPreparation,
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
            ConfigCandidateProject, UnexpectedDocsPreparation,
            cancellation.Token));
    }

    [Fact]
    public async Task ProjectSettings_PropagatesCompatibilityPreparationFailure()
    {
        var failure = new InvalidDataException("Compatibility inputs failed verification.");
        var settings = new PathPolicyProjectSettings(compatibilityInputs: _ =>
            Task.FromException<PathPolicyCompatibilityInputs>(failure));

        var early = await Assert.ThrowsAsync<InvalidDataException>(() => settings.PrepareCompatibilityAsync(
            [ConfigConsumerProject], CancellationToken.None));
        Assert.Same(failure, early);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => settings.ResolveCompilerInputsAsync(
            ConfigCandidateProject, UnexpectedDocsPreparation,
            CancellationToken.None));
        Assert.Same(failure, error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadAsync_UsesDocsOverlayForDiscoveryAndCompilerCapture(bool responseFile)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        const string project = "tests/fixtures/docs-concept-consumer/DocsConceptConsumer.csproj";
        const string source = "tests/fixtures/docs-concept-consumer/Consumer.cs";
        if (responseFile)
            WriteFile(snapshot, "tests/fixtures/docs-concept-consumer/Directory.Build.rsp", "-p:FromResponseFile=true");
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

        var context = Assert.Single(await scratch.LoadAsync([source], projectSettings: settings));

        Assert.Equal(responseFile ? 1 : 0, scratch.Stages.ResponseFileQueries);
        Assert.Equal(project, context.Owner.EntryPath);
        Assert.Equal("DocsConsumer", GetDeclaredTypeName(context));
        var overlay = settings.GetDocsOverlayArgument(project);
        var inputs = await settings.ResolveCompilerInputsAsync(project, UnexpectedDocsPreparation, CancellationToken.None);
        Assert.Equal(overlay, inputs.DocsOverlayArgument);
        Assert.Null(inputs.RestoreArguments);
        Assert.Null(settings.GetDocsOverlayArgument(ConfigCandidateProject));
        Assert.Null(settings.GetDocsOverlayArgument("examples/appsurface-likec4-package-consumer/Consumer.csproj"));
        Assert.Null(settings.GetDocsOverlayArgument("tests/unmapped/Consumer.csproj"));
    }

    private static Task<PathPolicyFixtureFeed> UnexpectedDocsPreparation(CancellationToken _) =>
        throw new InvalidOperationException("The Docs feed should not be prepared for this project.");

    [Fact]
    public async Task LoadAsync_ResolvesTransitiveDocsAndLikeC4ConsumersFromOneSourceBuiltFeed()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        const string likeC4 = "examples/appsurface-likec4-package-consumer/Fixture.cs";
        WriteLikeC4Consumer(snapshot, likeC4);
        WriteDocsPackageProjects(snapshot);
        WriteFile(snapshot, "Web/ForgeTrust.RazorWire/ForgeTrust.RazorWire.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="VerifyRazorWireGeneratedAssetsForPack" BeforeTargets="Restore;GenerateNuspec"
                      Condition="'$(VerifyRazorWireGeneratedAssetsBeforePack)' != 'false'">
                <Error Text="The compiler snapshot does not contain the browser build dependencies." />
              </Target>
            </Project>
            """);

        WriteFile(snapshot, "Web/ForgeTrust.AppSurface.Docs/DocsFixtureApi.cs", "public sealed class DocsFixtureApi { }");
        WriteFile(snapshot, "Directory.Packages.props", CentralPackageManagementProps);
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

        // Both owners use the same source-built family. Keep their project graphs and lock paths distinct.
        var contexts = await scratch.LoadAsync([consumer, likeC4]);
        Assert.Equal(2, contexts.Count);
        Assert.Equal(1, scratch.Stages.Inventory);

        // RazorWire shares the first traversal with the nine ordinary dependencies. Docs and LikeC4 follow.
        var feedRoot = TestPathUtils.PathUnder(scratch.CompilerScratch, nameof(PathPolicyFixturePackages.DocsCandidate));
        Assert.Equal(2, Directory.GetFiles(feedRoot, "*.log").Length);
        Assert.Equal(12, Directory.GetFiles(TestPathUtils.PathUnder(feedRoot, "feed"), "*.nupkg").Length);

        var docs = Assert.Single(contexts, context => context.Path == consumer);
        Assert.Equal("tests/fixtures/docs-native-consumer/Transitive/DocsNativeTransitive.csproj", docs.Owner.EntryPath);
        AssertTypeFromAssembly(docs, "DocsFixtureApi", "ForgeTrust.AppSurface.Docs");
        var module = Assert.Single(contexts, context => context.Path == likeC4);
        Assert.Equal("examples/appsurface-likec4-package-consumer/Consumer.csproj", module.Owner.EntryPath);
        AssertTypeFromAssembly(module, "LikeC4FixtureApi", "ForgeTrust.AppSurface.Docs.LikeC4");
    }

    private static void WriteLikeC4Consumer(string snapshot, string consumer)
    {
        WriteFile(snapshot, "Web/ForgeTrust.AppSurface.Docs.LikeC4/LikeC4FixtureApi.cs",
            "public sealed class LikeC4FixtureApi { }");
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
        WriteFile(snapshot, consumer, "public sealed class Consumer { public LikeC4FixtureApi Value { get; } = new(); }");
    }

    [Fact]
    public void DocsFeed_OnlyAddsTheOptionalModuleWhenItsConsumerIsPresent()
    {
        using var scratch = new ScratchDirectory();
        WriteFile(scratch.Snapshot, "tests/fixtures/docs-native-consumer/Bridge/DocsNativeBridge.csproj", MinimalSdkProject);
        var core = PathPolicyFixtureFeed.GetDocsPackagesToPack(scratch.Snapshot).ToArray();
        WriteFile(scratch.Snapshot, "examples/appsurface-likec4-package-consumer/Consumer.csproj", MinimalSdkProject);
        var withModule = PathPolicyFixtureFeed.GetDocsPackagesToPack(scratch.Snapshot).ToArray();
        Assert.Contains(core, package => package.Id == "ForgeTrust.AppSurface.Docs");
        Assert.DoesNotContain(core, package => package.Id == "ForgeTrust.AppSurface.Docs.LikeC4");
        Assert.Equal(core, withModule[..^1]);
        Assert.Equal("ForgeTrust.AppSurface.Docs.LikeC4", withModule[^1].Id);
    }

    [Fact]
    public async Task LoadAsync_ResolvesStandalonePackagePinsWithoutTruncatingTheScratchPathAtAComma()
    {
        using var scratch = new ScratchDirectory("compiler,outputs");
        var sentinel = TestPathUtils.PathUnder(scratch.Root, "compiler");
        await File.WriteAllTextAsync(sentinel, "keep");
        // As in the real sample, the script supplies its own version and relies on the SDK
        // for its framework. The enclosing repository enables central package management.
        WriteFile(scratch.Snapshot, "Directory.Packages.props", CentralPackageManagementProps);
        const string source = "examples/file-based-console/Program.cs";
        WriteFile(scratch.Snapshot, source, """
            #:property PublishAot=false
            #:package CliWrap@3.10.1
            System.Console.WriteLine(typeof(CliWrap.Cli).Name + typeof(CliWrap.Command).FullName);
            """);

        var context = Assert.Single(await scratch.LoadAsync([source]));

        Assert.Equal(source, context.Path);
        Assert.Equal(source, context.Owner.EntryPath);
        AssertTypeFromAssembly(context, "CliWrap.Cli", "CliWrap");
        AssertTypeFromAssembly(context, "CliWrap.Command", "CliWrap");
        Assert.Equal("keep", await File.ReadAllTextAsync(sentinel));
    }

    private static void WriteDocsPackageProjects(string root)
    {
        foreach (var (id, projectPath) in PathPolicyFixtureFeed.GetDocsPackagesToPack(root))
        {
            var packageProject = $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <PackageId>{id}</PackageId>
                  </PropertyGroup>
                  <Target Name="CheckCompilerPackProperties" BeforeTargets="Restore;GenerateNuspec"
                          Condition="'$(VerifyRazorWireGeneratedAssetsBeforePack)' != ''">
                    <Error Text="RazorWire pack settings leaked into {id}." />
                  </Target>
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

        var error = await Assert.ThrowsAsync<ArgumentException>(() => PathPolicyCompilation.LoadAsync(
            snapshot, [sourcePath], TestDotnetHost.ResolveExisting(), scratch.CompilerScratch, CancellationToken.None));

        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_DistinguishesAbsentAndUnownedSourcesDuringCompilerDiscovery()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        WriteFile(snapshot, "Unowned.cs", "internal static class Unowned { }\n");
        WriteFile(snapshot, "Empty.cs", "// This file has no compiler directives.\n");
        WriteFile(snapshot, "BuildOnly/BuildOnly.csproj", "<Project />");
        foreach (var ignored in new[] { ".git", "bin", "obj", "node_modules", "artifacts", "TestResults" })
            WriteFile(snapshot, ignored + "/Generated.csproj", "This malformed project should not be evaluated.");

        var absent = await Assert.ThrowsAsync<FileNotFoundException>(() => scratch.LoadAsync(["Missing.cs"]));
        Assert.Equal(default, scratch.Stages);
        var unowned = await scratch.LoadAsync(["Unowned.cs"]);

        Assert.Contains("absent from this snapshot: 'Missing.cs'", absent.Message, StringComparison.Ordinal);
        Assert.Empty(unowned);
    }

    [Fact]
    public async Task LoadAsync_UsesVerifiedPackageInputsForCandidateAndHistoricalCompilerCaptures()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var packageInputs = TestPathUtils.PathUnder(scratch.Root, "inputs");
        WriteCompatibilityPackages(packageInputs, includeCompilerAssemblies: true);
        var inputs = PathPolicyCompatibilityInputs.Load(packageInputs, CompatibilitySnapshot, "Release", CompatibilityPackageInventory);
        (string Project, string Version, string TypeName)[] projects =
        [
            (ConfigCandidateProject, CandidatePackageVersion, "CandidateConfig"),
            (ConfigConsumerProject, PreviousPackageVersion, "HistoricalConfig"),
            (ConfigPluginProject, PreviousPackageVersion, "HistoricalConfig"),
        ];
        using var inventoryReader = File.OpenText(CompatibilityPackageInventory);
        var inventory = ConfigCompatibilityPackageInventory.Read(inventoryReader);
        var candidateVersionProperty = inventory.Single(package => package.Id == "ForgeTrust.AppSurface.Config").VersionProperty;
        const string authoredLock = """{"version":1,"dependencies":{"net10.0":{}}}""";
        var sources = new Dictionary<string, (string Project, string LockFile, string TypeName)>(StringComparer.Ordinal);
        foreach (var (project, version, typeName) in projects)
        {
            Assert.NotNull(PathPolicyCompatibilityInputs.GetConfigPackageFamily(project));
            var fixture = Path.GetDirectoryName(project)!;
            var source = TestPathUtils.RelativePath(fixture, "Input.cs").Replace('\\', '/');
            var lockFile = TestPathUtils.PathUnder(snapshot, fixture, "packages.lock.json");
            sources.Add(source, (project, lockFile, typeName));
            var versionProperty = version == CandidatePackageVersion ? candidateVersionProperty : "AppSurfacePackageVersion";
            var condition = version == CandidatePackageVersion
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
            File.WriteAllText(lockFile, authoredLock);
            WriteFile(snapshot, source, $"public sealed class BootstrapCompilerInput {{ public {typeName} Config {{ get; }} = new(); }}");
        }

        var preparations = 0;
        var settings = new PathPolicyProjectSettings(compatibilityInputs: _ =>
        {
            preparations++;
            return Task.FromResult(inputs);
        }, copyHistorical: () => inputs.CopyHistoricalTo(scratch.CompilerScratch));
        // Start with the historical consumer, as an ordering restore can do before a late
        // candidate is discovered. Exercise the copied feed in both real historical captures.
        await settings.ResolveCompilerInputsAsync(ConfigConsumerProject, UnexpectedDocsPreparation, CancellationToken.None);
        Assert.Equal(0, preparations);
        var historicalRoot = Assert.Single(Directory.GetDirectories(scratch.CompilerScratch));
        var progress = new List<string>();
        var contexts = await scratch.LoadAsync(sources.Keys, reportProgress: progress.Add, projectSettings: settings);
        Assert.Equal(1, preparations);
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 0, Individual: 3, ForcedCaptures: 0),
            scratch.Stages);
        Assert.Contains("checking fixture and fallback source ownership", progress);
        Assert.Contains("captured project context 1", progress);
        Assert.Equal(sources.Count, contexts.Count);
        foreach (var (source, (project, lockFile, typeName)) in sources)
        {
            var context = Assert.Single(contexts, item => item.Path == source);
            Assert.Equal("BootstrapCompilerInput", GetDeclaredTypeName(context));
            AssertTypeFromAssembly(context, typeName, "ForgeTrust.AppSurface.Config");
            Assert.DoesNotContain(BoundModel(context).Compilation.GetDiagnostics(),
                diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Equal(project, context.Owner.EntryPath);
            Assert.Equal(authoredLock, File.ReadAllText(lockFile));
            var root = project == ConfigCandidateProject ? packageInputs : historicalRoot;
            var lockName = Path.GetFileNameWithoutExtension(project) + ".packages.lock.json";
            Assert.True(File.Exists(TestPathUtils.PathUnder(root, lockName)));
        }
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

        Assert.Null(PathPolicyCompatibilityInputs.GetConfigPackageFamily(project));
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
        Directory.CreateDirectory(scratch.CompilerScratch);
        WriteFile(scratch.Snapshot, "scripts/verify-config-compatibility.sh", $"printf '%s\\n' '{output}'\nexit 23\n");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyCompatibilityInputs.PrepareAsync(scratch.Root, scratch.Snapshot, CompatibilitySnapshot,
                "Release", scratch.CompilerScratch, TestDotnetHost.ResolveExisting(), CancellationToken.None));

        Assert.Contains($"Release compatibility packages for '{CompatibilitySnapshot}' (exit 23)", error.Message, StringComparison.Ordinal);
        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        var feed = TestPathUtils.PathUnder(scratch.CompilerScratch, "compatibility-inputs");
        Assert.False(File.Exists(TestPathUtils.PathUnder(feed, "previous.NuGet.Config")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(feed, "candidate.NuGet.Config")));
    }

    private const string ConfigCandidateProject =
        "tests/config-key-compatibility/candidate-bootstrap/CandidateBootstrap.csproj";
    private const string ConfigConsumerProject =
        "tests/config-key-compatibility/previous-consumer/PreviousConsumer.csproj";
    private const string ConfigPluginProject =
        "tests/config-key-compatibility/previous-provider-plugin/PreviousProviderPlugin.csproj";
    private const string CompatibilitySnapshot = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PreviousPackageVersion = "1.0.0-historical";
    private const string CandidatePackageVersion = "2.0.0-candidate";
    private static string CompatibilityPackageInventory => TestPathUtils.PathUnder(
        FindRepositoryRoot(), "tests", "config-key-compatibility", "package-family.tsv");

    // This fixture exercises the consumer's isolated restore and compiler binding. Emit the one
    // distinguishing type directly so neither version needs a producer project, restore or SDK pack.
    private static void WriteConfigCompilerPackage(string path, string version, string typeName)
    {
        const string id = "ForgeTrust.AppSurface.Config";
        var compilation = CSharpCompilation.Create(id,
            [CSharpSyntaxTree.ParseText($"public sealed class {typeName} {{ }}")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
        using var package = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(package.CreateEntry(id + ".nuspec").Open()))
            writer.Write($"""
                <package><metadata>
                  <id>{id}</id><version>{version}</version>
                  <authors>AppSurface</authors><description>Compiler fixture</description>
                </metadata></package>
                """);
        using var assembly = package.CreateEntry($"lib/net10.0/{id}.dll").Open();
        var result = compilation.Emit(assembly);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    private static void WriteCompatibilityPackages(string root, string configuration = "Release",
        bool includeCompilerAssemblies = false)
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
                var path = TestPathUtils.PathUnder(root, package);
                if (includeCompilerAssemblies && id == "ForgeTrust.AppSurface.Config")
                {
                    Directory.CreateDirectory(TestPathUtils.PathUnder(root, family));
                    WriteConfigCompilerPackage(path, version, family == "candidate" ? "CandidateConfig" : "HistoricalConfig");
                }
                else
                    WriteFile(root, package, package);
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
        var expanded = new[] { "Scripts/Removed.cs", "Projects/Removed.csproj" };

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            scratch.LoadAsync([], expandOwners: expanded));
        Directory.CreateDirectory(snapshot);

        var contexts = await scratch.LoadAsync([], expandOwners: expanded);

        Assert.Empty(contexts);
    }

    [Fact]
    public async Task LoadAsync_DistinguishesSdkEvaluationFromCompileFailures()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        const string project = "Project/Example.csproj";
        const string source = "Project/Example.cs";

        WriteFile(snapshot, project, "<Project>");
        WriteFile(snapshot, source, "public sealed class Example { MissingType Field = default!; }");
        var evaluationError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scratch.LoadAsync([source]));
        Assert.Contains("MSBuild item evaluation failed for 'Project/Example.csproj'", evaluationError.Message, StringComparison.Ordinal);
        Assert.Contains("MSB", evaluationError.Message, StringComparison.Ordinal);

        WriteFile(snapshot, project, MinimalSdkProject);
        var compileError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scratch.LoadAsync([source]));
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
        const string script = "Scripts/Broken.cs";
        WriteFile(snapshot, script, $"""
            {directive}
            global::System.Console.WriteLine(UnknownVariable);
            """);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scratch.LoadAsync([], expandOwners: [script]));

        Assert.Contains($"{stage} failed for 'Scripts/Broken.cs'", error.Message, StringComparison.Ordinal);
        Assert.Contains(diagnostic, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LoadAsync_RejectsBuildTargetsThatDoNotProduceCSharpCompilerArguments()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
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
            scratch.LoadAsync(["Project/Input.cs"]));

        Assert.Contains("SDK returned no C# compiler arguments for 'Project/Custom.csproj|net10.0|Release'",
            error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_RejectsIncompleteOrInvalidCapturedCompilerInputs()
    {
        using var scratch = new ScratchDirectory();
        var cases = new (string Name, string Change, string Diagnostic)[]
        {
            ("Arguments", "<ItemGroup><CscCommandLineArgs Include='/nullable:invalid' /></ItemGroup>",
                "Roslyn could not parse SDK compiler arguments"),
            ("Reference", "<ItemGroup><CscCommandLineArgs Include='/reference:Vanished.dll' /></ItemGroup>",
                "could not be resolved"),
            ("Source", "<Delete Files='Input.cs' />", "SDK compiler input is missing"),
            ("Generated", "<PropertyGroup><CompilerGeneratedFilesOutputPath>obj/missing-generated</CompilerGeneratedFilesOutputPath></PropertyGroup>",
                "did not create the compiler-generated source directory"),
        };
        foreach (var (name, change, _) in cases)
        {
            WriteFile(scratch.Snapshot, $"{name}/{name}.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <Target Name="AmendCompilerOutput" AfterTargets="Build">
                    {change}
                  </Target>
                </Project>
                """);
            WriteFile(scratch.Snapshot, $"{name}/Input.cs", "public sealed class CompilerInput { }");
        }

        // The SDK writes every response before the first invalid owner stops the public load.
        var failure = await Record.ExceptionAsync(() =>
            scratch.LoadAsync(cases.Select(item => $"{item.Name}/Input.cs").ToArray()));
        Assert.NotNull(failure);
        Assert.Contains(cases, item => failure.Message.Contains(item.Diagnostic, StringComparison.Ordinal));
        Assert.Equal(1, scratch.Stages.Inventory);
        Assert.Equal(1, scratch.Stages.Batches);
        Assert.Equal(0, scratch.Stages.Individual);

        // Consume each real response independently so one bad argument cannot mask the other faults.
        var models = new PathPolicyModelBuilder(scratch.Snapshot, scratch.CompilerScratch);
        foreach (var (name, _, diagnostic) in cases)
        {
            var owner = new PathPolicyOwner($"{name}/{name}.csproj", "net10.0", "Release");
            var project = TestPathUtils.PathUnder(scratch.Snapshot, owner.EntryPath);
            var key = new ProjectCaptureKey(project, owner.TargetFramework);
            var file = Assert.Single(Directory.EnumerateDirectories(scratch.CompilerScratch)
                .Select(key.CaptureFile),
                File.Exists);
            var capture = Assert.IsType<CompilerCapture>(JsonSerializer.Deserialize<CompilerCapture>(await File.ReadAllTextAsync(file)));
            Assert.Empty(capture.GeneratedInputs);
            var error = await Record.ExceptionAsync(() =>
                models.BuildAsync(owner, capture, project, CancellationToken.None));
            Assert.NotNull(error);
            Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LoadAsync_CapturesSourcesAddedBeforeCoreCompileAndIgnoresPostBuildChanges()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        const string source = "Project/Input.cs";
        const string expanded = "Late/Inputs.csproj";
        WriteFile(snapshot, "Project/Inputs.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Remove="Late.cs" /></ItemGroup>
              <Target Name="AddLateCompileInput" BeforeTargets="CoreCompile">
                <ItemGroup><Compile Include="Late.cs" /></ItemGroup>
              </Target>
              <Target Name="ChangeCompileItemsAfterBuild" AfterTargets="Build">
                <ItemGroup>
                  <Compile Remove="Input.cs" />
                  <Compile Include="PostBuildOnly.cs" />
                </ItemGroup>
              </Target>
            </Project>
            """);
        WriteFile(snapshot, source, "public sealed class CompilerInput { }");
        WriteFile(snapshot, "Project/Late.cs", "public sealed class LateDirectInput { }");
        WriteFile(snapshot, "Project/Unrequested.cs", "public sealed class Unrequested { }");

        // Keep this owner empty at inventory time. Distinct names also work on case-insensitive volumes.
        WriteFile(snapshot, expanded, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <Target Name="AddLateCompileInput" BeforeTargets="CoreCompile">
                <ItemGroup>
                  <Compile Include="../Shared/Late.cs" />
                  <Compile Include="../Shared/Upper.CS" />
                </ItemGroup>
              </Target>
            </Project>
            """);
        WriteFile(snapshot, "Shared/Late.cs", "public sealed class LateCompilerInput { }");
        WriteFile(snapshot, "Shared/Upper.CS", "public sealed class UpperCompilerInput { }");

        var contexts = await scratch.LoadAsync([source, "Project/Late.cs"], expandOwners: [expanded]);

        Assert.Equal([source, "Project/Late.cs", "Shared/Late.cs", "Shared/Upper.CS"], contexts.Select(context => context.Path));
        Assert.Equal(["CompilerInput", "LateDirectInput", "LateCompilerInput", "UpperCompilerInput"],
            contexts.Select(GetDeclaredTypeName));
        Assert.All(contexts.Take(2), context =>
        {
            Assert.False(context.ExpandedOwner);
            Assert.Equal("Project/Inputs.csproj", context.Owner.EntryPath);
        });
        Assert.Same(BoundModel(contexts[0]).Compilation, BoundModel(contexts[1]).Compilation);
        Assert.All(contexts.Skip(2), context =>
        {
            Assert.True(context.ExpandedOwner);
            Assert.Equal(expanded, context.Owner.EntryPath);
        });
        Assert.Same(BoundModel(contexts[2]).Compilation, BoundModel(contexts[3]).Compilation);
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 0, ForcedCaptures: 0),
            scratch.Stages);
    }

    [Fact]
    public async Task LoadAsync_FindsDirectSourceAddedBeforeCoreCompile()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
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

        var context = Assert.Single(await scratch.LoadAsync([source]));

        Assert.Equal(source, context.Path);
        Assert.Equal(project, context.Owner.EntryPath);
        Assert.Equal("LateCompilerInput", GetDeclaredTypeName(context));
    }

    [Fact]
    public void CapturePlan_OrdersFallbackParentsBeforeGroupingOnlyEligibleOwners()
    {
        var root = NewRootPath();
        var parent = new ProjectCaptureKey(TestPathUtils.PathUnder(root, "src", "Parent.csproj"), "net10.0");
        var child = new ProjectCaptureKey(TestPathUtils.PathUnder(root, "src", "nested", "Child.csproj"), "net10.0");
        var peer = new ProjectCaptureKey(TestPathUtils.PathUnder(root, "peer", "Peer.csproj"), "net10.0");
        var isolated = new ProjectCaptureKey(TestPathUtils.PathUnder(root, "other", "Other.csproj"), "net10.0");
        ProjectCaptureKey[] pending = [child, isolated, peer, parent];
        var graph = new PathPolicyProjectGraph(pending.Select(key =>
            new ProjectInventory(key.ProjectPath, true, [new(key.TargetFramework, [], [])])
            {
                CanShareOrderingRestore = key == parent,
            }));
        var eligible = new HashSet<ProjectCaptureKey> { peer, child };

        var plan = PathPolicyCapturePlan.Create(root, "Debug", graph, pending, eligible, CancellationToken.None);

        Assert.Empty(plan.ParentBatches);
        Assert.Equal([parent], plan.BeforeNested);
        var batch = Assert.Single(plan.Batches);
        Assert.Equal([child, peer], batch.Projects);
        Assert.Equal("Debug", batch.Settings.Configuration);
        Assert.True(plan.RequiresOrderingRestore);
        Assert.True(plan.SharedRestoreCandidates.SetEquals([parent.ProjectPath, child.ProjectPath, peer.ProjectPath]));

        // After the individual owners finish, the one remaining traversal restores both owners itself.
        var remaining = PathPolicyCapturePlan.Create(root, "Debug", graph, [child, peer], eligible,
            CancellationToken.None);
        Assert.Empty(remaining.BeforeNested);
        Assert.Equal([child, peer], Assert.Single(remaining.Batches).Projects);
        Assert.False(remaining.RequiresOrderingRestore);
        Assert.Empty(remaining.SharedRestoreCandidates);
    }

    [Fact]
    public void CapturePlan_BatchesOnlyIndependentOutermostParentsBeforeNestedBuilds()
    {
        var root = NewRootPath();
        ProjectCaptureKey Owner(string directory) =>
            new(TestPathUtils.PathUnder(root, directory, "Owner.csproj"), "net10.0");
        ProjectCaptureKey[] parents = [Owner("a"), Owner("b"), Owner("c")];
        ProjectCaptureKey[] middle = [Owner("a/middle"), Owner("b/middle")];
        ProjectCaptureKey[] children = [Owner("a/middle/child"), Owner("b/middle/child"), Owner("c/child")];
        ProjectCaptureKey[] pending = [.. children, .. middle, .. parents];
        var graph = new PathPolicyProjectGraph(pending.Select(key =>
            new ProjectInventory(key.ProjectPath, true, [new(key.TargetFramework, [], [])])));
        var eligible = pending.ToHashSet();
        eligible.Remove(parents[2]); // Nearest-owner fallback, still required before c/child.

        var plan = PathPolicyCapturePlan.Create(root, "Release", graph, pending, eligible, CancellationToken.None);

        Assert.True(plan.RequiresOrderingRestore);
        Assert.Equal(parents[..2], Assert.Single(plan.ParentBatches).Projects);
        Assert.Equal([.. parents, .. middle], plan.BeforeNested);
        Assert.Equal(children, Assert.Single(plan.Batches).Projects);

        // A restored filter may isolate an outer caller. A later layer must never fill its place.
        eligible.Remove(parents[0]);
        var isolated = PathPolicyCapturePlan.Create(root, "Release", graph, pending, eligible, CancellationToken.None);
        Assert.Empty(isolated.ParentBatches);
        Assert.Equal(plan.BeforeNested, isolated.BeforeNested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CapturePlan_TwoTransitiveBatchesNeedAnOrderingRestoreOnlyWithNestedProjects(bool unselectedNestedProjects)
    {
        var root = NewRootPath();
        ProjectCaptureKey Owner(string directory) =>
            new(TestPathUtils.PathUnder(root, directory, "Owner.csproj"), "net10.0");
        ProjectCaptureKey[] libraries = [Owner("First"), Owner("Second")];
        ProjectCaptureKey[] clients = [Owner("FirstClient"), Owner("SecondClient")];
        ProjectCaptureKey[] pending = [.. libraries, .. clients];
        var bridge = Owner("Bridge").ProjectPath;
        List<ProjectInventory> projects = [
            .. libraries.Select(key => new ProjectInventory(key.ProjectPath, true, [new("net10.0", [], [])])),
            new(bridge, true, [new("net10.0", [], [.. libraries.Select(key => key.ProjectPath)])]),
            .. clients.Select(key => new ProjectInventory(key.ProjectPath, true, [new("net10.0", [], [bridge])])),
        ];
        if (unselectedNestedProjects)
        {
            projects.Add(new(TestPathUtils.PathUnder(root, "src", "Parent.csproj"), true, [new("net10.0", [], [])]));
            projects.Add(new(TestPathUtils.PathUnder(root, "src", "nested", "Child.csproj"), true, [new("net10.0", [], [])]));
        }
        var graph = new PathPolicyProjectGraph(projects);

        var plan = PathPolicyCapturePlan.Create(root, "Release", graph, pending, pending.ToHashSet(), CancellationToken.None);

        Assert.Empty(plan.BeforeNested);
        Assert.Collection(plan.Batches,
            batch => Assert.Equal(clients, batch.Projects),
            batch => Assert.Equal(libraries, batch.Projects));
        Assert.Equal(unselectedNestedProjects, plan.RequiresOrderingRestore);
    }

    [Fact]
    public void ProjectGraph_TraversesBothDirectionsAcrossFrameworksAndCycles()
    {
        var root = NewRootPath();
        var app = TestPathUtils.PathUnder(root, "App.csproj");
        var bridge = TestPathUtils.PathUnder(root, "Bridge.csproj");
        var library = TestPathUtils.PathUnder(root, "Library.csproj");
        var external = TestPathUtils.PathUnder(root, "External.csproj");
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
        var root = NewRootPath();
        var app = TestPathUtils.PathUnder(root, "App.csproj");
        var alternateCase = TestPathUtils.PathUnder(root, "app.csproj");
        var library = TestPathUtils.PathUnder(root, "Library.csproj");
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
        var root = NewRootPath();
        var direct = TestPathUtils.PathUnder(root, "Direct.csproj");
        var alternateCase = TestPathUtils.PathUnder(root, "direct.csproj");
        var dependency = TestPathUtils.PathUnder(root, "Dependency.csproj");
        var context = new ProjectEvaluationContext("net10.0", [], [direct]);
        string[] initial = [direct, alternateCase, dependency];

        var single = context.ReconcileReferences(initial, singleTarget: true);
        var inner = context.ReconcileReferences(initial, singleTarget: false);

        string[] expected = OperatingSystem.IsWindows() ? [direct, dependency] : [direct, alternateCase, dependency];
        Assert.Equal(expected, single.ProjectReferences);
        Assert.Equal([direct], inner.ProjectReferences);
    }

    [Fact]
    public async Task LoadAsync_ExpandsConsumersWithAReferenceVisibleOnlyDuringDiscovery()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        const string project = "Library/Library.csproj";
        WriteFile(snapshot, project, MinimalSdkProject);
        WriteFile(snapshot, "Library/Library.cs", "public class Library { }");
        const string consumer = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <IncludeLibrary Condition="'$(TargetFramework)' == ''">true</IncludeLibrary>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup Condition="'$(IncludeLibrary)' == 'true'">
                <ProjectReference Include="../Library/Library.csproj" />
              </ItemGroup>
            </Project>
            """;
        // Expand from the library. Each consumer needs its own discovery-only edge to be selected.
        WriteFile(snapshot, "Consumer/Consumer.csproj", consumer);
        WriteFile(snapshot, "Consumer/Consumer.cs", "public class Consumer { }");
        WriteFile(snapshot, "Response/Response.csproj", consumer);
        WriteFile(snapshot, "Response/Directory.Build.rsp", "-p:DefineConstants=FROM_RESPONSE");
        WriteFile(snapshot, "Response/Response.cs", "public class Response { }");
        WriteFile(snapshot, "Unrelated/Unrelated.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Unrelated/Unrelated.cs", "public class Unrelated { }");

        var contexts = await scratch.LoadAsync([], expandOwners: [project]);

        Assert.Equal(["Consumer", "Library", "Response"], contexts.Select(GetDeclaredTypeName));
        Assert.Equal(1, scratch.Stages.ResponseFileQueries);
    }

    private const string EarlyImportSource = "Unrelated/Source.cs";

    /// <summary>Adds the same independent owner to an individual capture and a traversal.</summary>
    /// <remarks>Keep the props local to this owner so the other projects retain their own import behavior.</remarks>
    private static void WriteEarlyImportOwner(ScratchDirectory scratch)
    {
        var snapshot = scratch.Snapshot;
        WriteFile(snapshot, "Unrelated/Directory.Build.props", """
            <Project>
              <PropertyGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <DefineConstants>$(DefineConstants);FRAMEWORK_KNOWN</DefineConstants>
              </PropertyGroup>
            </Project>
            """);
        // The extra source is outside both compiler roots. Both transports must report the
        // package root to bind it, and the generator output directory to find Generated.cs.
        WriteFile(scratch.Root, "packages/Shared.cs", "public class Shared { }");
        WriteFile(snapshot, "Unrelated/Owner.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <IsTestProject>true</IsTestProject>
              </PropertyGroup>
              <ItemGroup><Compile Include="../../packages/Shared.cs" /></ItemGroup>
              <Target Name="PublishCaptureInputs" AfterTargets="Build">
                <PropertyGroup><NuGetPackageRoot>$(MSBuildProjectDirectory)/../../packages/</NuGetPackageRoot></PropertyGroup>
                <WriteLinesToFile File="$(CompilerGeneratedFilesOutputPath)/Generated.cs" Lines="public class Generated { }" />
              </Target>
            </Project>
            """);
        WriteFile(snapshot, EarlyImportSource, """
            public class Unrelated : Shared
            {
            #if FRAMEWORK_KNOWN
                public string Build(string root) => System.IO.Path.Combine(root, "child");
            #endif
            }
            """);
    }

    /// <summary>Requires the inner framework during early imports and both compiler input roots in the capture.</summary>
    private static void AssertEarlyImportOwner(PathPolicySourceContext context)
    {
        Assert.Equal(EarlyImportSource, context.Path);
        Assert.Equal(new PathPolicyOwner("Unrelated/Owner.csproj", "net10.0", "Release"), context.Owner);
        Assert.True(context.IsTest);
        var model = BoundModel(context);
        Assert.NotNull(model.Compilation.GetTypeByMetadataName("Shared"));
        Assert.NotNull(model.Compilation.GetTypeByMetadataName("Generated"));
        Assert.Equal("Path.Combine", Assert.Single(PathPolicyRules.Scan(model, CancellationToken.None)).Rule);
    }

    [Fact]
    public async Task LoadAsync_PreservesFrameworkConditionalImportsAndExcludesReferencingProjectsFromBatches()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        const string framework = "'$(TargetFramework)' == 'net10.0'";
        var conditions = new Dictionary<string, string>
        {
            ["Framework"] = framework,
            ["Capture"] = framework + " and '$(ProvideCommandLineArgs)' == 'true' and '$(EmitCompilerGeneratedFiles)' == 'true'",
        };
        var sources = new List<string> { EarlyImportSource };
        WriteEarlyImportOwner(scratch);
        foreach (var (name, condition) in conditions)
        {
            WriteFile(snapshot, $"{name}/Library/Library.csproj", MinimalSdkProject);
            WriteFile(snapshot, $"{name}/Library/Directory.Build.props", $"""
                <Project>
                  <PropertyGroup Condition="{condition}">
                    <CustomAfterMicrosoftCommonTargets>$(MSBuildThisFileDirectory)Extra.targets</CustomAfterMicrosoftCommonTargets>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Library/Extra.targets", $"""
                <Project>
                  <PropertyGroup><DefineConstants>$(DefineConstants);CUSTOM_{name}</DefineConstants></PropertyGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Library/Source.cs", $$"""
                public class {{name}}Library
                {
                #if CUSTOM_{{name}}
                    public string Build(string root) => System.IO.Path.Combine(root, "child");
                #endif
                }
                """);
            WriteFile(snapshot, $"{name}/Consumer/Consumer.csproj", MinimalSdkProject);
            WriteFile(snapshot, $"{name}/Consumer/Directory.Build.props", $"""
                <Project>
                  <ItemGroup Condition="{framework}">
                    <ProjectReference Include="../Library/Library.csproj" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Consumer/Source.cs", $"public class {name}Consumer : {name}Library {{ }}");
            sources.Add($"{name}/Library/Source.cs");
            sources.Add($"{name}/Consumer/Source.cs");
        }

        var contexts = await scratch.LoadAsync(sources);

        Assert.Equal(sources.Order(StringComparer.Ordinal), contexts.Select(context => context.Path));
        foreach (var name in conditions.Keys)
        {
            var library = Assert.Single(contexts, context => context.Path == $"{name}/Library/Source.cs");
            Assert.Equal(name + "Library", GetDeclaredTypeName(library));
            var finding = Assert.Single(PathPolicyRules.Scan(BoundModel(library), CancellationToken.None));
            Assert.Equal("Path.Combine", finding.Rule);
            var consumer = Assert.Single(contexts, context => context.Path == $"{name}/Consumer/Source.cs");
            Assert.Equal(name + "Consumer", GetDeclaredTypeName(consumer));
            Assert.NotNull(BoundModel(consumer).Compilation.GetTypeByMetadataName(name + "Library"));
        }
        AssertEarlyImportOwner(contexts[^1]);
        // Neither caller may join the unrelated project. Its early import runs in an individual build.
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 0, Individual: 5, ForcedCaptures: 0),
            scratch.Stages);
    }

    [Fact]
    public async Task LoadAsync_KeepsRestoreWarningsAndBuildNoticesOutOfIndividualCompilerResults()
    {
        using var scratch = new ScratchDirectory("compiler,outputs");
        const string source = "Library%HOME%/Source.cs";
        WriteFile(scratch.Snapshot, "Library%HOME%/Directory.Build.rsp", "-p:DefineConstants=FROM_RESPONSE");
        WriteFile(scratch.Snapshot, "Library%HOME%/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="WarnDuringRestore" BeforeTargets="Restore">
                <Warning Code="NU1903" Text="Audit warning from the base revision" />
              </Target>
              <UsingTask TaskName="WriteNotice" TaskFactory="RoslynCodeTaskFactory"
                         AssemblyFile="$(MSBuildToolsPath)/Microsoft.Build.Tasks.Core.dll">
                <Task>
                  <Code Type="Fragment" Language="cs">System.Console.WriteLine("/build: prerequisite notice");</Code>
                </Task>
              </UsingTask>
              <Target Name="Notice" BeforeTargets="CoreCompile"><WriteNotice /></Target>
            </Project>
            """);
        WriteFile(scratch.Snapshot, source, "public class Library { }");

        var contexts = await scratch.LoadAsync([source]);

        Assert.Equal("Library", GetDeclaredTypeName(Assert.Single(contexts)));
        // Forwarding a path containing percent signs could expand an environment variable.
        Assert.Equal(2, scratch.Stages.ResponseFileQueries);
        Assert.Equal(1, scratch.Stages.Individual);
        var logs = TestPathUtils.PathUnder(scratch.CompilerScratch, "path-policy-logs");
        var capture = Assert.Single(Directory.EnumerateFiles(logs, "path-policy-compile-*.log"));
        var log = await File.ReadAllTextAsync(capture);
        Assert.Contains("NU1903", log);
        Assert.Contains("/build: prerequisite notice", log, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(scratch.Snapshot, ".path-policy-*.json"));
    }

    [Fact]
    public async Task LoadAsync_FilteredSolutionKeepsResponseFileOwnersWithoutProgress()
    {
        using var scratch = new ScratchDirectory();
        var root = scratch.Snapshot;
        WriteFile(root, "ForgeTrust.AppSurface.slnx", """
            <Solution>
              <Project Path="Hosted/Hosted.csproj" />
              <Project Path="Project/Project.csproj" />
              <Project Path="Subtree/Child/Child.csproj" />
            </Solution>
            """);
        foreach (var (directory, project) in new[] { ("Project", "Project.csproj"), ("Subtree/Child", "Child.csproj") })
        {
            var projectRoot = TestPathUtils.PathUnder(root, directory.Split('/'));
            WriteFile(projectRoot, project, MinimalSdkProject);
            WriteFile(projectRoot, "packages.lock.json", """{"version":1,"dependencies":{"net10.0":{}}}""");
        }
        // The filtered build needs the assembly but must leave this response-file owner
        // to its own SDK invocation. Exercise both paths with the same three projects.
        WriteFile(root, "Hosted/Hosted.csproj", MinimalSdkProject.Replace("</Project>", """
            <ItemGroup><ProjectReference Include="../Project/Project.csproj" /></ItemGroup>
            </Project>
            """, StringComparison.Ordinal));
        WriteFile(root, "Hosted/packages.lock.json", """
            {"version":1,"dependencies":{"net10.0":{"project":{"type":"Project"}}}}
            """);
        WriteFile(root, "Project/Dependency.cs", "public class Dependency { }");
        WriteFile(root, "Hosted/Source.cs", """
            #warning Fixture diagnostic from hosted compilation
            public class Hosted : Dependency { }
            """);
        WriteFile(root, "Project/MSBuild.rsp", "-p:DefineConstants=PROJECT");
        WriteFile(root, "Subtree/Directory.Build.rsp", "-p:DefineConstants=SUBTREE");
        WriteFile(root, "Project/Source.cs", """
            #if PROJECT
            public class ProjectInput { }
            #endif
            """);
        WriteFile(root, "Subtree/Child/Source.cs", """
            #if SUBTREE
            public class SubtreeInput { }
            #endif
            """);
        // Exercise a warning with no observer. The repository-level filtered build checks delivery
        // to a real observer without compiling this three-project graph a second time.
        var options = new PathPolicyCompilationOptions()
        {
            SolutionBuild = new(SolutionBuildMode.FilteredBaseline, root),
        };

        var sources = await PathPolicyCompilation.LoadAsync(root,
            ["Hosted/Source.cs", "Project/Source.cs", "Subtree/Child/Source.cs"], TestDotnetHost.ResolveExisting(),
            scratch.CompilerScratch, CancellationToken.None, options);

        Assert.Equal(3, sources.Count);
        Assert.Empty(Assert.IsType<AnalyzedSourceContext>(sources[0]).Findings);
        Assert.Equal("ProjectInput", GetDeclaredTypeName(sources[1]));
        Assert.Equal("SubtreeInput", GetDeclaredTypeName(sources[2]));

        var captures = Assert.Single(Directory.EnumerateDirectories(scratch.CompilerScratch),
            path => File.Exists(TestPathUtils.PathUnder(path, "merge-base.slnf")));
        var hosted = new ProjectCaptureKey(TestPathUtils.PathUnder(root, "Hosted", "Hosted.csproj"), "net10.0");
        var dependency = new ProjectCaptureKey(TestPathUtils.PathUnder(root, "Project", "Project.csproj"), "net10.0");
        Assert.False(File.Exists(dependency.CaptureFile(captures)));
        var response = await File.ReadAllTextAsync(hosted.CaptureFile(captures));
        Assert.Empty(Assert.IsType<CompilerCapture>(JsonSerializer.Deserialize<CompilerCapture>(response)).GeneratedInputs);
    }

    private const string ResponseSelectedFrameworks = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFrameworks Condition="'$(MultiTarget)' == 'true'">netstandard2.1;net10.0</TargetFrameworks>
          </PropertyGroup>
        </Project>
        """;

    [Fact]
    public async Task LoadAsync_IsolatesResponseFileAndBatchCapturesInEscapedScratch()
    {
        using var scratch = new ScratchDirectory("compiler%3Boutputs;batch,items");
        // Guard both delimiter boundaries and the path produced by decoding the literal percent escape.
        string[] siblings = ["compiler", "compiler%3Boutputs", "compiler%3Boutputs;batch", "compiler;outputs;batch,items"];
        foreach (var sibling in siblings)
            WriteFile(scratch.Root, sibling, "preserve");
        var snapshot = scratch.Snapshot;
        // The ancestor response must select both frameworks and set the symbol for each capture.
        WriteFile(snapshot, "First/Directory.Build.rsp", "-p:MultiTarget=true\n-p:DefineConstants=FROM_DIRECTORY");
        WriteFile(snapshot, "First/Library/First.csproj", ResponseSelectedFrameworks);
        WriteFile(snapshot, "Second/MSBuild.rsp", "-p:DefineConstants=FROM_PROJECT");
        foreach (var name in new[] { "Second", "Third", "Fourth" })
            WriteFile(snapshot, $"{name}/{name}.csproj", MinimalSdkProject);
        WriteFile(snapshot, "First/Library/Source.cs", """
            public class First
            {
            #if FROM_DIRECTORY && !FROM_PROJECT
                public string Build(string root) => System.IO.Path.Combine(root, "child");
            #endif
            }
            """);
        WriteFile(snapshot, "Second/Source.cs", """
            public class Second
            {
            #if FROM_PROJECT && !FROM_DIRECTORY
                public string Build(string root) => System.IO.Path.Combine(root, "child");
            #endif
            }
            """);
        WriteFile(snapshot, "Third/Source.cs", """
            #if FROM_DIRECTORY || FROM_PROJECT
            #error The response file belongs to the other project.
            #endif
            public class Third { }
            """);
        WriteFile(snapshot, "Fourth/Source.cs", "public class Fourth { }");

        var progress = new List<string>();
        string[] responseFileSources = ["First/Library/Source.cs", "Second/Source.cs"];
        var contexts = await scratch.LoadAsync([.. responseFileSources, "Third/Source.cs", "Fourth/Source.cs"],
            reportProgress: progress.Add);

        foreach (var sibling in siblings)
            Assert.Equal("preserve", await File.ReadAllTextAsync(TestPathUtils.PathUnder(scratch.Root, sibling)));
        Assert.Equal(Enumerable.Range(1, 5).Select(index => $"captured project context {index}"),
            progress.Where(message => message.StartsWith("captured project context ", StringComparison.Ordinal)));
        Assert.Equal(["First", "First", "Fourth", "Second", "Third"], contexts.Select(GetDeclaredTypeName));
        Assert.Equal(["net10.0", "netstandard2.1"], contexts.Where(item => item.Path == responseFileSources[0])
            .Select(context => context.Owner.TargetFramework));
        Assert.Single(contexts, item => item.Path == responseFileSources[1]);
        foreach (var context in contexts.Where(item => responseFileSources.Contains(item.Path)))
        {
            var finding = Assert.Single(PathPolicyRules.Scan(BoundModel(context), CancellationToken.None));
            Assert.Equal("Path.Combine", finding.Rule);
        }
        Assert.Equal(new PathPolicyStageSummary(Inventory: 3, Batches: 1, Individual: 3, ForcedCaptures: 0,
            ResponseFileQueries: 2), scratch.Stages);
    }

    [Fact]
    public async Task LoadAsync_DiscoversLinkedSourcesAndDependenciesFromAnAncestorResponseFile()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        // Both files must participate. The project switch overrides the ancestor default.
        WriteFile(snapshot, "Packages/Directory.Build.rsp", "-p:IncludeLink=true\n-p:Owner=Directory");
        // The explicit framework evaluation must recognize the instance already pinned by discovery.
        WriteFile(snapshot, "Packages/Library/MSBuild.rsp", "-p:Owner=Library\n-p:TargetFramework=net10.0");
        WriteFile(snapshot, "Packages/Library/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup Condition="'$(IncludeLink)' == 'true' and '$(Owner)' == 'Library'">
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

        var contexts = await scratch.LoadAsync(["Shared/Linked.cs", "Consumer/Source.cs", "Other/Source.cs"]);

        Assert.Equal(["Consumer", "Other", "Linked"], contexts.Select(GetDeclaredTypeName));
        var stages = scratch.Stages;
        Assert.Equal(1, stages.ResponseFileQueries);
        Assert.Equal(0, stages.Batches);
        Assert.Equal(3, stages.Individual);
    }

    [Fact]
    public async Task LoadAsync_DiscoversEveryFrameworkSelectedByAResponseFileAboveTheSnapshot()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        WriteFile(scratch.Root, "Directory.Build.rsp", "-p:MultiTarget=true");
        WriteFile(snapshot, "Library/Library.csproj", ResponseSelectedFrameworks);
        WriteFile(snapshot, "Other folder/Related.csproj", ResponseSelectedFrameworks);
        WriteFile(snapshot, "Library/Source.cs", "public class Library { }");

        var contexts = await scratch.LoadAsync(["Library/Source.cs"]);

        Assert.Equal(["net10.0", "netstandard2.1"], contexts.Select(context => context.Owner.TargetFramework));
        Assert.Equal(1, scratch.Stages.ResponseFileQueries);
        var inventoryPath = Assert.Single(Directory.EnumerateFiles(scratch.CompilerScratch, "path-policy-items-*.result.json"));
        var inventory = JsonSerializer.Deserialize<ProjectInventory[]>(await File.ReadAllTextAsync(inventoryPath))!;
        Assert.Equal(2, inventory.Length);
        Assert.All(inventory, project =>
        {
            Assert.False(project.CanBatch);
            Assert.False(project.CanShareOrderingRestore);
            Assert.True(project.MayWriteReferences);
            Assert.Equal(["net10.0", "netstandard2.1"], project.Contexts.Select(item => item.TargetFramework));
        });
    }

    [Fact]
    public async Task LoadAsync_IdentifiesTheFailingProjectInASharedResponseScope()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        WriteFile(snapshot, "Directory.Build.rsp", "-p:CheckImport=true");
        WriteFile(snapshot, "First/First.csproj", MinimalSdkProject);
        WriteFile(snapshot, "First/Source.cs", "public class First { }");
        WriteFile(snapshot, "Second/Second.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="Missing.targets" Condition="'$(CheckImport)' == 'true'" />
            </Project>
            """);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scratch.LoadAsync(["First/Source.cs"]));

        Assert.StartsWith("MSBuild item evaluation failed for 'Second/Second.csproj'", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, scratch.Stages.ResponseFileQueries);
    }

    [Fact]
    public async Task LoadAsync_ReportsTheOwnerWhenAResponseFileIncludeIsMissing()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        WriteFile(snapshot, "Library/Directory.Build.rsp", "@missing.rsp");
        WriteFile(snapshot, "Library/Library.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Library/Source.cs", "public class Library { }");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scratch.LoadAsync(["Library/Source.cs"]));

        Assert.Contains("MSBuild item evaluation failed for 'Library/Library.csproj'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_IsolatesCoLocatedProjectsAndTheirConsumers()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        var requested = new List<string>();
        foreach (var name in new[] { "First", "Second" })
        {
            // Keep the two collisions independent. Neither referenced library is selected directly.
            WriteCoLocatedProject("Direct", name);
            requested.Add($"Direct/{name}.cs");
            WriteCoLocatedProject("Libraries", name);
            WriteFile(snapshot, $"{name}/Caller.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Libraries/{name}.csproj" /></ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Source.cs", $"public class {name}Caller : {name}Library {{ }}");
            requested.Add($"{name}/Source.cs");

            WriteFile(snapshot, $"Other{name}/Other.csproj", MinimalSdkProject);
            WriteFile(snapshot, $"Other{name}/Source.cs", $"public class Other{name} {{ }}");
            requested.Add($"Other{name}/Source.cs");
        }

        var contexts = await scratch.LoadAsync(requested);

        Assert.Equal(requested.Order(StringComparer.Ordinal), contexts.Select(context => context.Path));
        Assert.Equal(["First", "Second", "FirstCaller", "OtherFirst", "OtherSecond", "SecondCaller"],
            contexts.Select(GetDeclaredTypeName));
        AssertTypeFromAssembly(contexts[2], "FirstLibrary", "First");
        AssertTypeFromAssembly(contexts[5], "SecondLibrary", "Second");
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 4, ForcedCaptures: 0),
            scratch.Stages);

        void WriteCoLocatedProject(string directory, string name)
        {
            WriteFile(snapshot, $"{directory}/{name}.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                  </PropertyGroup>
                  <ItemGroup><Compile Include="{name}.cs" /></ItemGroup>
                </Project>
                """);
            var type = directory == "Direct" ? name : $"{name}Library";
            WriteFile(snapshot, $"{directory}/{name}.cs", $"public class {type} {{ }}");
        }
    }

    [Fact]
    public async Task LoadAsync_IsolatesIntermediatePathsThatConvergeOnlyAfterRestore()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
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

        var contexts = await scratch.LoadAsync(["First/Source.cs", "Second/Source.cs"]);

        Assert.Equal(["First", "Second"], contexts.Select(GetDeclaredTypeName));
        // Discovery admits both. The filter sees the redirected intermediate directory and builds neither.
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 2, ForcedCaptures: 0),
            scratch.Stages);
    }

    [Fact]
    public async Task LoadAsync_SharesTheLockedRestoreButSeparatesCompilerBatchesByFramework()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        WriteFile(snapshot, "Library/Library.csproj", NetStandardProject);
        WriteFile(snapshot, "Library/Source.cs", """
            #if !NETSTANDARD2_1
            #error A referencing project's framework must not override the library's framework.
            #endif
            public class Library { }
            """);
        WriteFile(snapshot, "Library/packages.lock.json", """
            { "version": 1, "dependencies": { ".NETStandard,Version=v2.1": {} } }
            """);
        // The unselected parent triggers an ordering restore. Both consumers can share a
        // compiler traversal, but its framework must never override the library's lock.
        WriteFile(snapshot, "src/Owner.csproj", MinimalSdkProject);
        foreach (var name in new[] { "First", "Second" })
        {
            WriteFile(snapshot, $"src/{name}/Owner.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../../Library/Library.csproj" /></ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"src/{name}/packages.lock.json", """
                { "version": 1, "dependencies": { "net10.0": { "library": { "type": "Project" } } } }
                """);
            WriteFile(snapshot, $"src/{name}/Source.cs", $"public class {name} : Library {{ }}");
        }

        var contexts = await scratch.LoadAsync(["Library/Source.cs"],
            expandOwners: ["src/First/Owner.csproj", "src/Second/Owner.csproj"]);

        Assert.Equal(["Library", "First", "Second"], contexts.Select(GetDeclaredTypeName));
        Assert.Equal(["netstandard2.1", "net10.0", "net10.0"], contexts.Select(context => context.Owner.TargetFramework));
        AssertTypeFromAssembly(contexts[1], "Library", "Library");
        AssertTypeFromAssembly(contexts[2], "Library", "Library");
        Assert.Equal(1, scratch.Stages.Restores);
        Assert.Equal(2, scratch.Stages.Inventory);
        Assert.Equal(1, scratch.Stages.Batches);
        Assert.Equal(1, scratch.Stages.Individual);
    }

    [Fact]
    public async Task LoadAsync_IsolatesReferencesThatBypassFrameworkNegotiation()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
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

        var contexts = await scratch.LoadAsync(consumers.Keys.Select(name => $"{name}/Source.cs").ToArray());

        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 2, ForcedCaptures: 0),
            scratch.Stages);
        Assert.Equal(consumers.Count, contexts.Count);
        foreach (var context in contexts)
        {
            var expected = consumers[GetDeclaredTypeName(context)].Length == 0 ? "NegotiatedFramework" : "ExplicitFramework";
            Assert.NotNull(BoundModel(context).Compilation.GetTypeByMetadataName(expected));
        }
    }

    [Fact]
    public async Task LoadAsync_IsolatesDirectAndTransitiveOverridesWhileOrdinaryReferencesShareABatch()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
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
        WriteSelectedConsumer("WebProfileOnly", metadata: "GlobalPropertiesToRemove=\";WebPublishProfileFile\"");
        WriteSelectedConsumer("EmptyOverrides", metadata: "AdditionalProperties=\"\" SkipGetTargetFrameworkProperties=\"false\"");
        WriteSelectedConsumer("Replace", metadata: "Properties=\"Variant=Custom\"", dependencyType: "CustomLibrary");
        // These switches only change eligibility. Check the real SDK inventory for each one.
        // Replace, the bridges and the restored references still compile both assembly variants.
        var overrides = new Dictionary<string, string>
        {
            ["Platform"] = "SetPlatform=\"Platform=AnyCPU\"",
            ["Config"] = "SetConfiguration=\"Configuration=Release\"",
            ["Remove"] = "GlobalPropertiesToRemove=\"WebPublishProfileFile;Variant\"",
            ["Undefine"] = "UndefineProperties=\"Variant\"",
        };
        foreach (var (name, metadata) in overrides)
            WriteConsumer(name, "Library", metadata, "Library");

        selected.Sort(StringComparer.Ordinal);
        var contexts = await scratch.LoadAsync(selected.Select(name => $"{name}/Source.cs").ToArray());

        var inventoryPath = Assert.Single(Directory.EnumerateFiles(scratch.CompilerScratch, "path-policy-items-*.result.json"));
        var inventory = JsonSerializer.Deserialize<ProjectInventory[]>(await File.ReadAllTextAsync(inventoryPath))!;
        foreach (var name in overrides.Keys)
        {
            var project = Assert.Single(inventory, item => Path.GetFileNameWithoutExtension(item.ProjectPath) == name);
            Assert.False(project.CanBatch, name);
        }
        Assert.Equal(selected, contexts.Select(GetDeclaredTypeName));
        Assert.All(contexts, context => Assert.DoesNotContain(BoundModel(context).Compilation.GetDiagnostics(),
            item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        var batchOwners = Directory.EnumerateFiles(snapshot, "batch-owner.txt", SearchOption.AllDirectories)
            .SelectMany(File.ReadAllLines).Order(StringComparer.Ordinal);
        string[] expectedBatchOwners = ["EmptyOverrides", "WebProfileOnly"];
        Assert.Equal(expectedBatchOwners, batchOwners);
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1,
            Individual: selected.Count - expectedBatchOwners.Length, ForcedCaptures: 0), scratch.Stages);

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
        var snapshot = scratch.Snapshot;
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

        var contexts = await scratch.LoadAsync(["Caller/Source.cs", "Library/Source.cs"]);

        Assert.Equal(["Caller", "Library"], contexts.Select(GetDeclaredTypeName));
        Assert.NotNull(BoundModel(contexts[0]).Compilation.GetTypeByMetadataName("Library"));
        // Building Caller can leave Library up to date, so the SDK may need to recapture its arguments.
        var stages = scratch.Stages;
        Assert.Equal(1, stages.Batches);
        Assert.Equal(2, stages.Individual);
    }

    [Fact]
    public async Task LoadAsync_LeavesCyclicProjectReferencesToIndividualSdkDiagnostics()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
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
            scratch.LoadAsync(["First/Source.cs", "Second/Source.cs"], cancellationToken: timeout.Token));

        Assert.Contains("SDK compiler-context acquisition failed for 'First/Owner.csproj|net10.0|Release'", error.Message,
            StringComparison.Ordinal);
        var stages = scratch.Stages;
        Assert.Equal(0, stages.Batches);
        Assert.Equal(1, stages.Individual);
    }

    [Fact]
    public async Task LoadAsync_SeparatesTransitiveOwnersAndCapturesEachBatchWithoutIndividualRetries()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        string[] requested =
            ["First/Library.cs", "FirstClient/Client.cs", "Second/Library.cs", "SecondClient/Client.cs", "src/Parent.cs"];
        // Exercise both transitive batches with a real ordering constraint. The parent must
        // finish before either client builds the unselected child through Bridge.
        WriteNestedProjects(snapshot);
        WriteFile(snapshot, "Bridge/Bridge.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../First/First.csproj" />
                <ProjectReference Include="../Second/Second.csproj" />
                <ProjectReference Include="../src/nested/Child.csproj" />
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
            WriteFile(snapshot, $"{name}Client/Client.cs", $"public class {name}Client : Bridge {{ public Child Nested => new Child(); }}");
        }

        var progress = new List<string>();
        var contexts = await scratch.LoadAsync(requested, reportProgress: progress.Add);

        Assert.Equal(requested, contexts.Select(context => context.Path));
        Assert.Equal(["First", "FirstClient", "Second", "SecondClient", "Parent"], contexts.Select(GetDeclaredTypeName));
        AssertTypeFromAssembly(contexts[1], "Child", "Child");
        AssertTypeFromAssembly(contexts[3], "Child", "Child");
        Assert.All(contexts, context => Assert.DoesNotContain(BoundModel(context).Compilation.GetDiagnostics(),
            item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        // The parent shares NuGet's restore with both transitive batches but must still compile first.
        Assert.Equal(new PathPolicyStageSummary(Inventory: 2, Batches: 2, Individual: 1, ForcedCaptures: 0,
            Restores: 1), scratch.Stages);
        var timings = progress.Where(line => line.StartsWith("SDK ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(6, timings.Length);
        Assert.All(timings, line =>
        {
            Assert.Matches(@"^SDK \w+ [0-9]+ms \(exit 0\) ", line);
            Assert.DoesNotContain(scratch.Root, line, StringComparison.Ordinal);
        });
        Assert.Contains("discovery", timings[0], StringComparison.Ordinal);
        Assert.Contains("ordering", timings[2], StringComparison.Ordinal);
        var restore = Assert.Single(timings, line => line.StartsWith("SDK Restore ", StringComparison.Ordinal));
        Assert.Contains("FirstClient/Client.csproj", restore, StringComparison.Ordinal);
        Assert.Contains("SecondClient/Client.csproj", restore, StringComparison.Ordinal);
        Assert.Contains(timings, line => line.StartsWith("SDK Batch ", StringComparison.Ordinal)
            && line.Contains("First/First.csproj|net10.0|Release", StringComparison.Ordinal)
            && line.Contains("Second/Second.csproj|net10.0|Release", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LoadAsync_CapturesParentBeforeNestedBuildOutputsEnterItsCompileGlob()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        // Each parent must be captured before its own child's generated attributes exist.
        // Keep the two response files in different trees. Each symbol must stay with its entry project.
        string[] roots = ["ordinary", "response", "childResponse"];
        foreach (var root in roots)
        {
            WriteFile(snapshot, $"{root}/Parent.csproj", MinimalSdkProject);
            WriteFile(snapshot, $"{root}/nested/Child.csproj", MinimalSdkProject);
            WriteFile(snapshot, $"{root}/nested/Shared.cs", """
                #if PARENT
                public class ResponseParent { }
                #elif CHILD
                public class ResponseChild { }
                #else
                public class Shared { }
                #endif
                """);
        }
        WriteFile(snapshot, "response/MSBuild.rsp", "-p:DefineConstants=PARENT");
        WriteFile(snapshot, "childResponse/nested/MSBuild.rsp", "-p:DefineConstants=CHILD");
        // The fallback parent has no selected source until CoreCompile. Its child joins
        // the other ordinary children only after this parent's glob has been captured.
        WriteFile(snapshot, "fallback/Parent.csproj", ProjectWithLateSource);
        WriteFile(snapshot, "fallback/Late.cs", "public class Late { }");
        WriteFile(snapshot, "fallback/nested/Child.csproj", MinimalSdkProject);
        WriteFile(snapshot, "fallback/nested/Child.cs", "public class Child { }");

        var contexts = await scratch.LoadAsync([.. roots.Select(root => $"{root}/nested/Shared.cs"), "fallback/Late.cs"],
            expandOwners: ["fallback/nested/Child.csproj"]);

        foreach (var root in roots)
        {
            var owners = contexts.Where(context => context.Path == $"{root}/nested/Shared.cs").ToArray();
            Assert.Equal([$"{root}/Parent.csproj", $"{root}/nested/Child.csproj"], owners.Select(context => context.Owner.EntryPath));
            Assert.Equal(root == "response" ? "ResponseParent" : "Shared", GetDeclaredTypeName(owners[0]));
            Assert.Equal(root == "childResponse" ? "ResponseChild" : "Shared", GetDeclaredTypeName(owners[1]));
        }
        var late = Assert.Single(contexts, context => context.Path == "fallback/Late.cs");
        Assert.Equal("fallback/Parent.csproj", late.Owner.EntryPath);
        Assert.Equal("Late", GetDeclaredTypeName(late));
        var child = Assert.Single(contexts, context => context.Path == "fallback/nested/Child.cs");
        Assert.Equal("fallback/nested/Child.csproj", child.Owner.EntryPath);
        Assert.Equal("Child", GetDeclaredTypeName(child));
        // Each scope gets one discovery process before restore and another with the restored imports.
        // The ordinary and childResponse parents can compile together before the child batch.
        Assert.Equal(new PathPolicyStageSummary(Inventory: 6, Batches: 2, Individual: 3,
            ForcedCaptures: 0, Restores: 4, ResponseFileQueries: 4), scratch.Stages);
    }

    [Fact]
    public async Task LoadAsync_BuildsUnselectedParentDependenciesBeforeTheirNestedProjects()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        // Each child has a separate parent glob. The declared and target-created references
        // are visible immediately. The last caller only exposes its parent after its own restore.
        WriteTargetCreatedParentReference(snapshot, restoredImport: false, childProject: NetStandardProject);
        WriteRestoreDependentCaller(snapshot);
        WriteFile(snapshot, "zLater/MSBuild.rsp", "-p:DefineConstants=INDIVIDUAL");
        WriteFile(snapshot, "Declared/Library.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Declared/Library.cs", "public class Library { }");
        WriteFile(snapshot, "Declared/nested/Nested.csproj", NetStandardProject);
        WriteFile(snapshot, "Declared/nested/Nested.cs", "public class Nested { }");
        WriteFile(snapshot, "Consumer/Consumer.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Declared/Library.csproj" /></ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "Consumer/Consumer.cs", "public class Consumer : Library { }");

        var contexts = await scratch.LoadAsync(["Consumer/Consumer.cs", "zCaller/Source.cs", "zLater/Source.cs"],
            expandOwners: ["Declared/nested/Nested.csproj", "src/nested/Child.csproj", "Later/nested/Child.csproj"]);

        Assert.Equal(["Consumer", "Nested", "LaterChild", "Child", "Caller", "IndividualCaller"],
            contexts.Select(GetDeclaredTypeName));
        AssertTypeFromAssembly(contexts[0], "Library", "Library");
        AssertTypeFromAssembly(contexts[4], "Parent", "Parent");
        AssertTypeFromAssembly(contexts[5], "LaterParent", "LaterParent");
        Assert.Equal(["net10.0", "netstandard2.1", "netstandard2.1", "netstandard2.1", "net10.0", "net10.0"],
            contexts.Select(context => context.Owner.TargetFramework));
        // The explicit project reference already orders Consumer before the nested projects.
        // Only the restore-dependent caller needs a response file to force an individual restore.
        Assert.Equal(new PathPolicyStageSummary(Inventory: 4, Batches: 1, Individual: 3,
            ForcedCaptures: 0, Restores: 3, ResponseFileQueries: 2), scratch.Stages);
    }

    [Fact]
    public async Task LoadAsync_OrdersNestedOwnersAfterRestoreRevealsAnEnclosingDependency()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        // Use separate parent globs. Building either child too early breaks only its own caller.
        foreach (var name in new[] { "Direct", "Transitive" })
        {
            WriteFile(snapshot, $"{name}/Parent.csproj", MinimalSdkProject);
            WriteFile(snapshot, $"{name}/Parent.cs", $"public class {name}Parent {{ }}");
            WriteFile(snapshot, $"{name}/nested/Child.csproj", MinimalSdkProject);
            WriteFile(snapshot, $"{name}/nested/Child.cs", $"public class {name}Child {{ }}");
            var dependency = name == "Direct" ? "Direct/Parent.csproj" : "Bridge/Bridge.csproj";
            WriteFile(snapshot, $"z{name}/Caller.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup Condition="Exists('$(BaseIntermediateOutputPath)project.assets.json')">
                    <ProjectReference Include="../{dependency}" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"z{name}/Source.cs", $"public class {name}Caller : {name}Parent {{ }}");
        }
        WriteFile(snapshot, "Bridge/Bridge.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Transitive/Parent.csproj" /></ItemGroup>
            </Project>
            """);

        // Both callers sort after their nested projects. Each parent is only reachable after restore.
        var contexts = await scratch.LoadAsync(["zDirect/Source.cs", "zTransitive/Source.cs"],
            expandOwners: ["Direct/nested/Child.csproj", "Transitive/nested/Child.csproj"]);

        Assert.Equal(["DirectChild", "TransitiveChild", "DirectCaller", "TransitiveCaller"],
            contexts.Select(GetDeclaredTypeName));
        Assert.NotNull(BoundModel(contexts[2]).Compilation.GetTypeByMetadataName("DirectParent"));
        Assert.NotNull(BoundModel(contexts[3]).Compilation.GetTypeByMetadataName("TransitiveParent"));
        // The second inventory must see the newly restored edges without rediscovering sources.
        var passes = Directory.EnumerateFiles(scratch.CompilerScratch, "path-policy-items-*.result.json")
            .Select(path => JsonSerializer.Deserialize<ProjectInventory[]>(File.ReadAllText(path))!)
            .Select(projects => projects.SelectMany(project => project.Contexts).ToArray()).ToArray();
        var discovery = Assert.Single(passes, pass => pass.Any(context => context.CompilePaths.Length > 0));
        var refresh = Assert.Single(passes, pass => pass.All(context => context.CompilePaths.Length == 0));
        Assert.Equal(discovery.Length, refresh.Length);
        Assert.Equal(1, discovery.Sum(context => context.ProjectReferences.Length));
        Assert.Equal(3, refresh.Sum(context => context.ProjectReferences.Length));

        // Stop one traversal after restore, isolate both callers, then build the two children together.
        Assert.Equal(new PathPolicyStageSummary(Inventory: 2, Batches: 2, Individual: 2, ForcedCaptures: 0),
            scratch.Stages);
    }

    [Fact]
    public async Task LoadAsync_ReplansWhenRestoreRevealsATargetCreatedParentReference()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        // Keep this traversal free of response files. The initial batch must discover the new
        // reference during its own restore and stop before it writes the child's generated sources.
        WriteTargetCreatedParentReference(snapshot, restoredImport: true);
        WriteFile(snapshot, "Other/Other.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Other/Source.cs", "public class Other { }");

        var contexts = await scratch.LoadAsync(["zCaller/Source.cs", "Other/Source.cs"],
            expandOwners: ["src/nested/Child.csproj"]);

        Assert.Equal(["Other", "Child", "Caller"], contexts.Select(GetDeclaredTypeName));
        AssertTypeFromAssembly(contexts[2], "Parent", "Parent");
        Assert.Equal(new PathPolicyStageSummary(Inventory: 2, Batches: 2, Individual: 1, ForcedCaptures: 0),
            scratch.Stages);
    }

    private static void WriteTargetCreatedParentReference(string snapshot, bool restoredImport,
        string childProject = MinimalSdkProject)
    {
        WriteNestedProjects(snapshot, childProject);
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
    }

    [Fact]
    public async Task LoadAsync_RestoresLaterOwnersBeforeBuildingANestedFrameworkGroup()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        // Without any response files the two framework groups must share one ordering restore.
        WriteRestoreDependentCaller(snapshot);
        WriteFile(snapshot, "First/First.csproj", NetStandardProject);
        WriteFile(snapshot, "First/Source.cs", "public class First { }");
        WriteFile(snapshot, "zPeer/Peer.csproj", MinimalSdkProject);
        WriteFile(snapshot, "zPeer/Source.cs", "public class Peer { }");

        var contexts = await scratch.LoadAsync(["First/Source.cs", "zLater/Source.cs", "zPeer/Source.cs"],
            expandOwners: ["Later/nested/Child.csproj"]);

        Assert.Equal(["First", "LaterChild", "BatchCaller", "Peer"], contexts.Select(GetDeclaredTypeName));
        AssertTypeFromAssembly(contexts[2], "LaterParent", "LaterParent");
        Assert.Equal(["netstandard2.1", "netstandard2.1", "net10.0", "net10.0"],
            contexts.Select(context => context.Owner.TargetFramework));
        Assert.Equal(new PathPolicyStageSummary(Inventory: 2, Batches: 1, Individual: 2,
            ForcedCaptures: 0, Restores: 1), scratch.Stages);
    }

    private static void WriteRestoreDependentCaller(string snapshot)
    {
        WriteFile(snapshot, "Later/LaterParent.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Later/Parent.cs", "public class LaterParent { }");
        WriteFile(snapshot, "Later/nested/Child.csproj", NetStandardProject);
        WriteFile(snapshot, "Later/nested/Child.cs", "public class LaterChild { }");
        WriteFile(snapshot, "zLater/Caller.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup Condition="Exists('$(BaseIntermediateOutputPath)project.assets.json')">
                <ProjectReference Include="../Later/LaterParent.csproj" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "zLater/Source.cs", """
            #if INDIVIDUAL
            public class IndividualCaller : LaterParent { }
            #else
            public class BatchCaller : LaterParent { }
            #endif
            """);
    }

    [Fact]
    public async Task LoadAsync_StopsBeforeCompilationWhenAnIndividualOrderingRestoreFails()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        WriteFile(snapshot, "src/Parent.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/nested/Child.csproj", MinimalSdkProject);
        // The entry project looks ordinary until its imports are evaluated.
        WriteFile(snapshot, "src/nested/Directory.Build.targets", """
            <Project>
              <Target Name="RejectRestore" BeforeTargets="Restore">
                <Error Text="Child restore failed" />
              </Target>
            </Project>
            """);
        WriteFile(snapshot, "src/nested/Source.cs", "public class Shared { }");

        var progress = new List<string>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scratch.LoadAsync(["src/nested/Source.cs"], reportProgress: progress.Add));

        Assert.Matches(@"^SDK Restore [0-9]+ms \(exit [1-9][0-9]*\) src/nested/Child\.csproj$", progress.Last());
        Assert.Contains("SDK restore for compiler ordering failed for 'src/nested/Child.csproj'", error.Message, StringComparison.Ordinal);
        Assert.Contains("Child restore failed", error.Message, StringComparison.Ordinal);
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 0, Individual: 0, ForcedCaptures: 0, Restores: 2),
            scratch.Stages);
    }

    [Fact]
    public async Task LoadAsync_PreservesTheSdkBuildWhenTheParentReferencesItsNestedProject()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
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

        var context = Assert.Single(await scratch.LoadAsync(["src/Parent.cs"]));

        Assert.Equal("Parent", GetDeclaredTypeName(context));
        Assert.DoesNotContain(BoundModel(context).Compilation.GetDiagnostics(),
            item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task LoadAsync_BatchesSharedDependenciesAndPreservesEachCompilerContext()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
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
            scratch.LoadAsync(["Shared Lib/Shared.cs", "Linked.cs"]);

        var contexts = await LoadAsync();

        // The two consumers share one native reference build. The explicit owner has its own capture.
        Assert.Equal(["Release"], File.ReadAllLines(TestPathUtils.PathUnder(snapshot, "Shared Lib", "builds.txt")));
        var stages = scratch.Stages;
        Assert.Equal(1, stages.Inventory);
        Assert.Equal(1, stages.Batches);
        Assert.Equal(1, stages.Individual);
        Assert.Equal(["ProductionOwner", "TestOwner", "Shared"], contexts.Select(GetDeclaredTypeName));
        Assert.Equal([false, true, false], contexts.Select(context => context.IsTest));
        Assert.All(contexts, context => Assert.DoesNotContain(BoundModel(context).Compilation.GetDiagnostics(),
            item => item.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));

        // Incremental builds can omit compiler arguments. A second pass must still bind every owner.
        var warm = await LoadAsync();
        Assert.Equal(contexts.Select(context => context.Owner), warm.Select(context => context.Owner));
        Assert.Equal(contexts.Select(GetDeclaredTypeName), warm.Select(GetDeclaredTypeName));
    }

    [Fact]
    public async Task LoadAsync_PreservesCustomImportsAlongsideBatchedDriverResponseProperties()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        WriteConsumer("Always", "true");
        WriteConsumer("Discovery", "'$(TargetFramework)' == ''");
        // Each library must keep its import for a second caller too. The single-library
        // consumers above prevent either condition from hiding a failure of the other.
        WriteFile(snapshot, "Both/Owner.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../AlwaysLibrary/AlwaysLibrary.csproj" />
                <ProjectReference Include="../DiscoveryLibrary/DiscoveryLibrary.csproj" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "Both/Source.cs", "public class Both : AlwaysLibrary { public DiscoveryLibrary Value => new(); }");
        // A direct override also requires isolation even if its optional import is absent.
        WriteFile(snapshot, "Custom/Owner.csproj", """
            <Project Sdk="Microsoft.NET.Sdk" TreatAsLocalProperty="CustomAfterMicrosoftCommonTargets">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <CustomAfterMicrosoftCommonTargets>optional.targets</CustomAfterMicrosoftCommonTargets>
              </PropertyGroup>
            </Project>
            """);
        WriteFile(snapshot, "Custom/Source.cs", "public class Custom { }");

        // Use the two ordinary owners to verify response-file globals in the batch.
        // The four custom owners must each retain their own compiler entry point.
        WriteFile(scratch.CompilerScratch, "Directory.Build.rsp", "-p:IncludeLink=true -p:configuration=Debug");
        WriteFile(snapshot, "Library/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup Condition="'$(IncludeLink)' == 'true' and '$(Configuration)' == 'Release'">
                <Compile Include="../Shared/Linked.cs" />
              </ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "Shared/Linked.cs", "public class Linked { }");
        WriteEarlyImportOwner(scratch);

        var contexts = await scratch.LoadAsync(["Always/Source.cs", "Both/Source.cs", "Custom/Source.cs",
            "Discovery/Source.cs", "Shared/Linked.cs", EarlyImportSource]);

        Assert.Equal(["Always", "Both", "Custom", "Discovery", "Linked", "Unrelated"], contexts.Select(GetDeclaredTypeName));
        AssertEarlyImportOwner(contexts[5]);
        AssertTypeFromAssembly(contexts[0], "AlwaysLibrary", "AlwaysLibrary");
        AssertTypeFromAssembly(contexts[1], "AlwaysLibrary", "AlwaysLibrary");
        AssertTypeFromAssembly(contexts[1], "DiscoveryLibrary", "DiscoveryLibrary");
        AssertTypeFromAssembly(contexts[3], "DiscoveryLibrary", "DiscoveryLibrary");
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 4, ForcedCaptures: 0),
            scratch.Stages);

        void WriteConsumer(string name, string condition)
        {
            var library = $"{name}Library";
            WriteFile(snapshot, $"{library}/{library}.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup Condition="{condition}">
                    <CustomAfterMicrosoftCommonTargets>$(MSBuildProjectDirectory)/Library.targets</CustomAfterMicrosoftCommonTargets>
                  </PropertyGroup>
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{library}/Library.targets", """
                <Project>
                  <PropertyGroup><DefineConstants>$(DefineConstants);LIBRARY_IMPORT</DefineConstants></PropertyGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{library}/Library.cs", $$"""
                #if !LIBRARY_IMPORT
                #error The dependency's own import must run
                #endif
                public class {{library}} { }
                """);
            WriteFile(snapshot, $"{name}/Owner.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../{library}/{library}.csproj" /></ItemGroup>
                </Project>
                """);
            WriteFile(snapshot, $"{name}/Source.cs", $"public class {name} : {library} {{ }}");
        }
    }

    [Fact]
    public async Task LoadAsync_FailsTheEntireBatchIfOneSelectedProjectCannotCompile()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        foreach (var name in new[] { "Valid", "Broken" })
            WriteFile(snapshot, $"{name}/Owner.csproj", MinimalSdkProject);
        WriteFile(snapshot, "Valid/Source.cs", "public class Valid { }");
        WriteFile(snapshot, "Broken/Source.cs", "public class Broken : MissingBase { }");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scratch.LoadAsync(["Valid/Source.cs", "Broken/Source.cs"]));

        Assert.Contains("SDK compiler-context acquisition failed for 'Broken/Owner.csproj|net10.0|Release'", error.Message,
            StringComparison.Ordinal);
        Assert.Contains("MissingBase", error.Message, StringComparison.Ordinal);
        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 0, ForcedCaptures: 0),
            scratch.Stages);
    }

    [Fact]
    public async Task LoadAsync_ExpandsMultiTargetProjectReferencesAndCapturesWarmCompilerArguments()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;

        // A warm owner still performs its normal restore. Count the real SDK target so a
        // redundant restore hidden inside the forced compiler retry also fails this test.
        WriteFile(snapshot, "Directory.Build.targets", """
            <Project>
              <Target Name="CountRestores" BeforeTargets="Restore">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/restores.txt" Lines="$(MSBuildProjectName)" />
              </Target>
            </Project>
            """);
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
        var contexts = await scratch.LoadAsync([], expandOwners: expandedOwners);

        var contractContexts = contexts.Where(context => context.Path == "Contracts/SharedContract.cs").ToArray();
        Assert.Equal(2, contractContexts.Length);
        Assert.Contains(contractContexts, context => context.Owner.TargetFramework == "net10.0");
        Assert.Contains(contractContexts, context => context.Owner.TargetFramework == "netstandard2.0");
        Assert.All(contractContexts, context => Assert.Equal("SharedContract", GetDeclaredTypeName(context)));

        var consumerContext = Assert.Single(contexts, context => context.Path == "Consumer/Consumer.cs");
        Assert.Equal(new PathPolicyOwner("Consumer/Consumer.csproj", "net10.0", "Release"), consumerContext.Owner);
        Assert.Equal("Consumer", GetDeclaredTypeName(consumerContext));

        var progress = new List<string>();
        var warmedContexts = await scratch.LoadAsync([], expandOwners: expandedOwners, reportProgress: progress.Add);

        Assert.Contains("retrying compiler capture with incremental outputs disabled", progress);
        Assert.Equal(contexts.Select(context => (context.Path, context.Owner)),
            warmedContexts.Select(context => (context.Path, context.Owner)));
        Assert.True(File.Exists(TestPathUtils.PathUnder(snapshot, "Consumer", "packages.lock.json")));
        var stages = scratch.Stages;
        Assert.Equal(0, stages.Batches);
        Assert.Equal(3, stages.Individual);
        Assert.True(stages.ForcedCaptures > 0);
        Assert.Equal(Enumerable.Repeat("Contracts", 4),
            File.ReadAllLines(TestPathUtils.PathUnder(snapshot, "Contracts", "restores.txt")));
        Assert.Equal(Enumerable.Repeat("Consumer", 2),
            File.ReadAllLines(TestPathUtils.PathUnder(snapshot, "Consumer", "restores.txt")));
    }

    [Fact]
    public async Task LoadAsync_UsesAuthoredConsumerSettingsWithoutRepositoryDirectoryBuildImports()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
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

        var context = Assert.Single(await scratch.LoadAsync([source]));

        Assert.Equal("ExternalConsumer", GetDeclaredTypeName(context));
        Assert.Equal(new PathPolicyOwner(consumer + "/Packaged.csproj", "net10.0", "Release"), context.Owner);
    }

    [Fact]
    public async Task LoadAsync_ResolvesExplicitAndGlobbedFileBasedIncludes()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;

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

        var contexts = await scratch.LoadAsync(
            ["Scripts/Included/ExplicitSource.cs", "Scripts/Included/Nested/Deeper/GlobbedSource.cs"]);

        Assert.Equal(2, contexts.Count);
        Assert.All(contexts, context => Assert.Equal(new PathPolicyOwner("Scripts/App.cs", "net10.0", "Release"), context.Owner));
        Assert.NotNull(BoundModel(contexts[0]).Compilation.GetTypeByMetadataName(
            "PathPolicyFixture.Reference.ReferenceValue"));
        Assert.Equal("ExplicitSource", GetDeclaredTypeName(
            Assert.Single(contexts, context => context.Path == "Scripts/Included/ExplicitSource.cs")));
        Assert.Equal("GlobbedSource", GetDeclaredTypeName(
            Assert.Single(contexts, context => context.Path == "Scripts/Included/Nested/Deeper/GlobbedSource.cs")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(snapshot, "Scripts", "packages.lock.json")));

        var expanded = await scratch.LoadAsync([], expandOwners: ["Scripts/App.cs", "Reference/Reference.csproj"]);

        Assert.Equal(
            ["Reference/ReferenceValue.cs", "Scripts/App.cs", "Scripts/Included/ExplicitSource.cs", "Scripts/Included/Nested/Deeper/GlobbedSource.cs"],
            expanded.Select(context => context.Path));
    }

    [Fact]
    public async Task LoadAsync_BatchesExplicitFixtureOwnersAndKeepsStagedCompilationsSeparate()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        const string configProject = "Config/ForgeTrust.AppSurface.Config.Testing/ForgeTrust.AppSurface.Config.Testing.csproj";
        const string aspireProject = "Aspire/ForgeTrust.AppSurface.Aspire.Tests/ForgeTrust.AppSurface.Aspire.Tests.csproj";
        const string docsProject = "Web/ForgeTrust.AppSurface.Docs.Tests/ForgeTrust.AppSurface.Docs.Tests.csproj";
        const string razorProject = "Web/ForgeTrust.RazorWire.IntegrationTests/ForgeTrust.RazorWire.IntegrationTests.csproj";
        const string issueFixtures = "TestData/Issue164CSharpApi/**/*.cs";
        WriteFile(snapshot, configProject, MinimalSdkProject);
        WriteFile(snapshot, aspireProject, ExcludedFixtureTestProject("fixtures/**/*.cs"));
        WriteFile(snapshot, docsProject, ExcludedFixtureTestProject(issueFixtures));
        WriteFile(snapshot, "Web/ForgeTrust.AppSurface.Docs.Tests/Anchor.cs", "namespace PathPolicyFixture.Docs; public sealed class Anchor { }");
        WriteFile(snapshot, razorProject, ExcludedFixtureTestProject(issueFixtures));
        WriteFile(snapshot, "Web/ForgeTrust.RazorWire.IntegrationTests/Anchor.cs", "namespace PathPolicyFixture.Razor; public sealed class Anchor { }");

        // None of the requested sources is an ordinary Compile item. Only the explicit mappings
        // can select these projects. The two Issue164 directories intentionally repeat type names.
        (string Directory, string Project, bool IsTest, string[] Files)[] fixtures =
        [
            ("tests/config-package-consumer", configProject, false, ["Program.cs", "EnvironmentCandidateInspectionProof.cs",
                "ExplicitRegistrationExample.cs", "WorkerRootConfigs.cs", "WorkerStageProof.cs"]),
            ("tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/packed-cli", aspireProject, true,
                ["AlphaDecisionTests.cs", "OwnedChildTests.cs"]),
            ("Web/ForgeTrust.AppSurface.Docs.Tests/TestData/Issue164CSharpApi", docsProject, true,
                ["ApiFixtures.cs", "ChildFixtures.cs"]),
            ("Web/ForgeTrust.RazorWire.IntegrationTests/TestData/Issue164CSharpApi", razorProject, true,
                ["ApiFixtures.cs", "ChildFixtures.cs"]),
        ];
        var repository = FindRepositoryRoot();
        var sources = new List<string>();
        foreach (var fixture in fixtures)
        {
            foreach (var file in fixture.Files)
            {
                var path = TestPathUtils.RelativePath(fixture.Directory, file).Replace('\\', '/');
                WriteFile(snapshot, path, File.ReadAllText(TestPathUtils.PathUnder(repository, path.Split('/'))));
                sources.Add(path);
            }
        }

        const string project = "tools/ForgeTrust.AppSurface.Coverage.Dogfood/ForgeTrust.AppSurface.Coverage.Dogfood.csproj";
        const string headless = "tools/ForgeTrust.AppSurface.Coverage.Dogfood/fixtures/headless/Program.cs";
        const string example = "tools/ForgeTrust.AppSurface.Coverage.Dogfood/examples/CoverageFanInApiExample.cs";
        WriteFile(snapshot, project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Remove="fixtures/**/*.cs;examples/**/*.cs" /></ItemGroup>
            </Project>
            """);
        WriteFile(snapshot, "tools/ForgeTrust.AppSurface.Coverage.Dogfood/Program.cs", "System.Console.WriteLine(1);");
        WriteFile(snapshot, example, "public static class CoverageFanInApiExample { public static int Run() => 0; }");
        WriteFile(snapshot, headless, "internal static class Program { public static int Main() => CoverageFanInApiExample.Run(); }");

        // Request only the entry point. Its sibling is required for binding but must not be reported.
        sources.Add(headless);
        var contexts = await scratch.LoadAsync(sources);

        Assert.Equal(new PathPolicyStageSummary(Inventory: 1, Batches: 1, Individual: 0, ForcedCaptures: 0),
            scratch.Stages);
        Assert.Equal(sources.Order(StringComparer.Ordinal), contexts.Select(context => context.Path));
        Assert.Equal(fixtures.Length + 1, contexts.Select(context => BoundModel(context).Compilation)
            .Distinct(ReferenceEqualityComparer.Instance).Count());
        foreach (var fixture in fixtures)
        {
            var owner = new PathPolicyOwner(fixture.Project, "net10.0", "Release", fixture.Directory);
            Assert.Equal($"{fixture.Project}|net10.0|Release|fixture:{fixture.Directory}", owner.ToString());
            var group = contexts.Where(context => context.Owner == owner).ToArray();
            Assert.Equal(fixture.Files.Length, group.Length);
            foreach (var file in fixture.Files)
            {
                var path = TestPathUtils.RelativePath(fixture.Directory, file).Replace('\\', '/');
                var context = Assert.Single(group, candidate => candidate.Path == path);
                Assert.Equal(fixture.IsTest, context.IsTest);
                Assert.Same(BoundModel(group[0]).Compilation, BoundModel(context).Compilation);
                if (file is "ApiFixtures.cs" or "ChildFixtures.cs")
                    Assert.Equal(file == "ApiFixtures.cs" ? "FixtureService" : "ChildFixture", GetDeclaredTypeName(context));
            }
        }

        var program = Assert.Single(contexts, context => context.Path == headless);
        Assert.Equal(new PathPolicyOwner(project, "net10.0", "Release",
            "tools/ForgeTrust.AppSurface.Coverage.Dogfood/fixtures/headless"), program.Owner);
        Assert.False(program.IsTest);
        Assert.Equal("Program", GetDeclaredTypeName(program));
        Assert.DoesNotContain(BoundModel(program).Compilation.GetDiagnostics(),
            diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task LoadAsync_CompilesDeclaredStagedSourcesIndependentlyWithSharedSeedReceipt(bool responseFile, bool expandOwner)
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        const string replay = "tests/keycloak-identity-feasibility";
        const string project = replay + "/PathPolicyReplayFixtures.csproj";
        const string seedReceipt = replay + "/SeedReceipt.cs";
        const string lifecycleSource = replay + "/lifecycle-probe/Program.cs";
        const string renamedProbeSource = replay + "/renamed-probe/Program.cs";

        if (responseFile)
            WriteFile(snapshot, replay + "/Directory.Build.rsp", "-p:FromResponseFile=true");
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

        // Exercise both inventory readers and both selection paths. Each load must bind the
        // two staged programs independently. Only expansion should return the shared seed.
        var contexts = expandOwner
            ? await scratch.LoadAsync([], expandOwners: [project])
            : await scratch.LoadAsync([lifecycleSource, renamedProbeSource]);

        Assert.Equal(responseFile ? 1 : 0, scratch.Stages.ResponseFileQueries);
        Assert.Equal(1, scratch.Stages.Individual);
        Assert.Equal(0, scratch.Stages.ForcedCaptures);
        string[] selected = expandOwner ? [seedReceipt, lifecycleSource, renamedProbeSource] : [lifecycleSource, renamedProbeSource];
        Assert.Equal(selected.Order(StringComparer.Ordinal), contexts.Select(context => context.Path));
        Assert.All(contexts, context => Assert.Equal(expandOwner, context.ExpandedOwner));
        var lifecycleContext = Assert.Single(contexts, context => context.Path == lifecycleSource);
        var renamedProbeContext = Assert.Single(contexts, context => context.Path == renamedProbeSource);
        var lifecycleDirectory = replay + "/lifecycle-probe";
        var renamedProbeDirectory = replay + "/renamed-probe";
        Assert.Equal(new PathPolicyOwner(project, "net10.0", "Release", lifecycleDirectory), lifecycleContext.Owner);
        Assert.Equal(new PathPolicyOwner(project, "net10.0", "Release", renamedProbeDirectory), renamedProbeContext.Owner);
        Assert.Equal("PathPolicyReplayFixtures", BoundModel(lifecycleContext).Compilation.AssemblyName);
        Assert.Equal("NonFriendProbe", BoundModel(renamedProbeContext).Compilation.AssemblyName);

        var seedReceiptFullPath = TestPathUtils.PathUnder(snapshot, replay.Split('/').Append("SeedReceipt.cs").ToArray());
        var lifecycleSourceFullPath = TestPathUtils.PathUnder(snapshot, lifecycleSource.Split('/'));
        var renamedProbeFullPath = TestPathUtils.PathUnder(snapshot, renamedProbeSource.Split('/'));
        string[] AuthoredFixtureInputs(PathPolicySourceContext context) => BoundModel(context).Compilation.SyntaxTrees
            .Select(tree => tree.FilePath)
            .Where(path => path == seedReceiptFullPath || path == lifecycleSourceFullPath || path == renamedProbeFullPath)
            .Select(path => Path.GetRelativePath(snapshot, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { seedReceipt, lifecycleSource }.Order(StringComparer.Ordinal), AuthoredFixtureInputs(lifecycleContext));
        Assert.Equal(new[] { seedReceipt, renamedProbeSource }.Order(StringComparer.Ordinal), AuthoredFixtureInputs(renamedProbeContext));

        foreach (var context in new[] { lifecycleContext, renamedProbeContext })
        {
            var finding = Assert.Single(PathPolicyRules.Scan(BoundModel(context), CancellationToken.None));
            Assert.Equal("Path.Combine", finding.Rule);
            Assert.Contains("System.IO.Path.Combine", finding.Binding, StringComparison.Ordinal);
        }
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

        var contexts = await scratch.LoadAsync([], expandOwners: [project]);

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
        const string source = "Web/ForgeTrust.AppSurface.Docs.Tests/TestData/Issue164CSharpApi/ApiFixtures.cs";
        WriteFile(snapshot, source, "public sealed class UnownedFixture { }");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scratch.LoadAsync([source]));

        Assert.Contains("Path policy could not find the compiler project for explicit fixtures", error.Message, StringComparison.Ordinal);
        Assert.Contains("Web/ForgeTrust.AppSurface.Docs.Tests/ForgeTrust.AppSurface.Docs.Tests.csproj", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_RejectsAnSdkCompileInputOutsideTheSnapshot()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;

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
            scratch.LoadAsync(["Boundary/Inside.cs"]));

        Assert.Contains("Compiler source is outside this snapshot, scratch outputs, and restored packages", exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_RejectsExplicitFixtureDriftIntoTheMainCompileItems()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = scratch.Snapshot;
        const string docs = "Web/ForgeTrust.AppSurface.Docs.Tests";
        const string source = docs + "/TestData/Issue164CSharpApi/ApiFixtures.cs";
        WriteFile(snapshot, docs + "/ForgeTrust.AppSurface.Docs.Tests.csproj", MinimalSdkProject);
        WriteFile(snapshot, source, "public sealed class MisownedFixture { }");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scratch.LoadAsync([source]));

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

        Assert.Equal(TestPathUtils.PathUnder(project, core), PathPolicyModelBuilder.ResolveReferencePath(core, project, libraries));
        Assert.Equal(TestPathUtils.PathUnder(secondLibrary, "Shared.dll"),
            PathPolicyModelBuilder.ResolveReferencePath("Shared.dll", project, libraries));
        WriteFile(firstLibrary, "Shared.dll", "");
        Assert.Equal(TestPathUtils.PathUnder(firstLibrary, "Shared.dll"),
            PathPolicyModelBuilder.ResolveReferencePath("Shared.dll", project, libraries));
        Assert.Null(PathPolicyModelBuilder.ResolveReferencePath("Missing.dll", project, libraries));
        Assert.Null(PathPolicyModelBuilder.ResolveReferencePath(TestPathUtils.PathUnder(project, "Missing.dll"), project, libraries));
        Assert.Null(PathPolicyModelBuilder.ResolveReferencePath("", project, libraries));
    }

    [Fact]
    public void ResolveGeneratedFilesDirectory_UsesSdkPathSeparatorsAndRejectsExternalOutputs()
    {
        var root = NewRootPath();
        var snapshot = TestPathUtils.PathUnder(root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(root, "compiler");
        var project = TestPathUtils.PathUnder(snapshot, "Project", "Example.csproj");
        const string owner = "Project/Example.csproj|net10.0|Release";

        Assert.Equal(TestPathUtils.PathUnder(snapshot, "Project", "obj", "generated"),
            PathPolicyModelBuilder.ResolveGeneratedFilesDirectory(@"obj\generated", project, snapshot, compilerScratch, owner));
        var approved = TestPathUtils.PathUnder(compilerScratch, "generated");
        Assert.Equal(approved,
            PathPolicyModelBuilder.ResolveGeneratedFilesDirectory(approved, project, snapshot, compilerScratch, owner));
        var external = Assert.Throws<InvalidOperationException>(() => PathPolicyModelBuilder.ResolveGeneratedFilesDirectory(
            TestPathUtils.PathUnder(root, "outside"), project, snapshot, compilerScratch, owner));
        Assert.Contains("outside this snapshot and its scratch outputs", external.Message, StringComparison.Ordinal);
        var missing = Assert.Throws<InvalidOperationException>(() =>
            PathPolicyModelBuilder.ResolveGeneratedFilesDirectory("", project, snapshot, compilerScratch, owner));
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

    private static Microsoft.CodeAnalysis.SemanticModel BoundModel(PathPolicySourceContext context) =>
        Assert.IsType<BoundSourceContext>(context).Model;

    private static void AssertTypeFromAssembly(PathPolicySourceContext context, string typeName, string expectedAssembly)
    {
        var type = BoundModel(context).Compilation.GetTypeByMetadataName(typeName);
        Assert.NotNull(type);
        Assert.Equal(expectedAssembly, type.ContainingAssembly.Name);
    }

    private static string GetDeclaredTypeName(PathPolicySourceContext context)
    {
        var declaration = Assert.Single(BoundModel(context).SyntaxTree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>());
        return BoundModel(context).GetDeclaredSymbol(declaration)?.Name
            ?? throw new InvalidOperationException($"No declared class symbol was available for '{context.Path}'.");
    }

    private readonly record struct PathPolicyStageSummary(int Inventory, int Batches, int Individual, int ForcedCaptures,
        int Restores = 0, int ResponseFileQueries = 0);

    private static void WriteNestedProjects(string snapshot, string childProject = MinimalSdkProject)
    {
        WriteFile(snapshot, "src/Parent.csproj", MinimalSdkProject);
        WriteFile(snapshot, "src/Parent.cs", "public class Parent { }");
        WriteFile(snapshot, "src/nested/Child.csproj", childProject);
        WriteFile(snapshot, "src/nested/Child.cs", "public class Child { }");
    }

    private static void WriteFile(string root, string relativePath, string contents)
    {
        var path = TestPathUtils.PathUnder(root, relativePath.Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }

    private static string FindRepositoryRoot([CallerFilePath] string sourceFile = "")
        => TestPathUtils.FindRepoRoot(sourceFile);

    // Pure path and graph tests only need a unique name. ScratchDirectory creates it for SDK tests.
    private static string NewRootPath() => TestPathUtils.PathUnder(PhysicalTemporaryDirectory(),
        "appsurface-path-policy-context-" + Guid.NewGuid().ToString("N"));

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
        internal string Root { get; } = NewRootPath();

        // Keep both paths lazy on disk so absent-snapshot and SDK startup tests control what exists.
        internal string Snapshot { get; }
        internal string CompilerScratch { get; }
        internal PathPolicyStageSummary Stages { get; private set; }

        internal ScratchDirectory(string scratchName = "compiler")
        {
            Directory.CreateDirectory(Root);
            TestSdkSelection.CopyTo(Root);
            Snapshot = TestPathUtils.PathUnder(Root, "snapshot");
            CompilerScratch = TestPathUtils.PathUnder(Root, scratchName);
        }

        // A warm load reuses build outputs, but its counts describe only that load, even on failure.
        internal Task<IReadOnlyList<PathPolicySourceContext>> LoadAsync(IReadOnlyCollection<string> sources,
            IReadOnlyCollection<string>? expandOwners = null, Action<string>? reportProgress = null,
            CancellationToken cancellationToken = default, PathPolicyProjectSettings? projectSettings = null)
        {
            Stages = default;
            return PathPolicyCompilation.LoadAsync(Snapshot, sources, TestDotnetHost.ResolveExisting(),
                CompilerScratch, cancellationToken, new(ExpandOwners: expandOwners, ProjectSettings: projectSettings, ReportProgress: reportProgress,
                    RecordStage: RecordStage));
        }

        private void RecordStage(PathPolicyStageKind kind) => Stages = kind switch
        {
            PathPolicyStageKind.Inventory => Stages with { Inventory = Stages.Inventory + 1 },
            PathPolicyStageKind.ResponseFileInventory => Stages with
            {
                Inventory = Stages.Inventory + 1,
                ResponseFileQueries = Stages.ResponseFileQueries + 1,
            },
            PathPolicyStageKind.Restore => Stages with { Restores = Stages.Restores + 1 },
            PathPolicyStageKind.Batch => Stages with { Batches = Stages.Batches + 1 },
            PathPolicyStageKind.Individual => Stages with { Individual = Stages.Individual + 1 },
            PathPolicyStageKind.ForcedCapture => Stages with { ForcedCaptures = Stages.ForcedCaptures + 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        public void Dispose() => NativeEvidenceTestDirectory.Delete(Root);
    }
}
