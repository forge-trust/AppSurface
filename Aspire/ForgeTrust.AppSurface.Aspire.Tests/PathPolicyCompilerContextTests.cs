using System.Runtime.CompilerServices;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class PathPolicyCompilerContextTests
{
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
        Assert.Contains(contractContexts, context => context.Owner.EndsWith("|net10.0|Release", StringComparison.Ordinal));
        Assert.Contains(contractContexts, context => context.Owner.EndsWith("|netstandard2.0|Release", StringComparison.Ordinal));
        Assert.All(contractContexts, context => Assert.Equal("SharedContract", GetDeclaredTypeName(context)));

        var consumerContext = Assert.Single(contexts, context => context.Path == "Consumer/Consumer.cs");
        Assert.EndsWith("|net10.0|Release", consumerContext.Owner, StringComparison.Ordinal);
        Assert.Equal("Consumer", GetDeclaredTypeName(consumerContext));

        var logs = TestPathUtils.PathUnder(compilerScratch, "path-policy-logs");
        Directory.Delete(logs, recursive: true);
        var warmedContexts = await PathPolicyCompilation.LoadAsync(snapshot, [], TestDotnetHost.ResolveExisting(),
            compilerScratch, CancellationToken.None, expandOwners: expandedOwners);

        Assert.Equal(contexts.Select(context => (context.Path, context.Owner)),
            warmedContexts.Select(context => (context.Path, context.Owner)));
        Assert.NotEmpty(Directory.EnumerateFiles(logs, "*-capture.log"));
    }

    [Fact]
    public async Task LoadAsync_ResolvesExplicitAndGlobbedFileBasedIncludes()
    {
        using var scratch = new ScratchDirectory();
        var snapshot = TestPathUtils.PathUnder(scratch.Root, "snapshot");
        var compilerScratch = TestPathUtils.PathUnder(scratch.Root, "compiler");

        WriteFile(snapshot, "Scripts/App.cs", """
            #:project ../Reference/Reference.csproj
            #:include Included/ExplicitSource.cs
            #:include Included/Nested/**/*.cs

            global::System.Console.WriteLine(
                PathPolicyFixture.Script.ExplicitSource.Value + PathPolicyFixture.Script.GlobbedSource.Value
                + PathPolicyFixture.Reference.ReferenceValue.Value);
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
        Assert.All(contexts, context => Assert.Equal("Scripts/App.cs|net10.0|Release", context.Owner));
        Assert.NotNull(contexts[0].Model.Compilation.GetTypeByMetadataName(
            "PathPolicyFixture.Reference.ReferenceValue"));
        Assert.Equal("ExplicitSource", GetDeclaredTypeName(
            Assert.Single(contexts, context => context.Path == "Scripts/Included/ExplicitSource.cs")));
        Assert.Equal("GlobbedSource", GetDeclaredTypeName(
            Assert.Single(contexts, context => context.Path == "Scripts/Included/Nested/Deeper/GlobbedSource.cs")));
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
            Assert.Equal($"{project}|net10.0|Release|fixture:{Path.GetDirectoryName(fixture.Path)!.Replace('\\', '/')}", context.Owner);
            Assert.True(context.IsTest);
            Assert.Equal(fixture.Type, GetDeclaredTypeName(context));
        }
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

        internal ScratchDirectory() => Directory.CreateDirectory(Root);

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
