using System.Xml.Linq;

namespace ForgeTrust.AppSurface.PackageIndex.Tests;

public sealed class PackageProjectBatchTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("package-batch-");

    [Fact]
    public async Task MetadataMatchesDirectSdkQueriesAndUsesOneProcess()
    {
        var repository = TestPathUtils.PathUnder(_root.FullName, "repo%20copy");
        const string first = "One & Two/Library.csproj";
        const string second = "Tools/Command.csproj";
        Write(repository, first, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net9.0;net10.0</TargetFrameworks>
                <PackageType>Template</PackageType>
              </PropertyGroup>
            </Project>
            """);
        Write(repository, second, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <OutputType>Exe</OutputType>
                <PackAsTool>true</PackAsTool>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../One &amp; Two/Library.csproj" />
                <ProjectReference Include="../Ignored.csproj" ReferenceOutputAssembly="false" />
              </ItemGroup>
            </Project>
            """);
        // A direct SDK query sees the physical working directory on Unix, including literal percent escapes.
        var checkout = OperatingSystem.IsWindows()
            ? repository
            : Directory.CreateSymbolicLink(TestPathUtils.PathUnder(_root.FullName, "checkout"), repository).FullName;
        var recorder = new RecordingRunner();
        var provider = new DotNetProjectMetadataProvider(recorder);
        string[] projects = [first, second];
        var results = await provider.LoadMetadataAsync(checkout, projects, CancellationToken.None);

        var command = Assert.Single(recorder.Commands);
        Assert.False(Directory.Exists(Path.GetDirectoryName(command.Arguments[1])));
        Assert.Equal("net9.0;net10.0", results[first].TargetFramework);
        Assert.True(results[first].IsTemplate);
        Assert.True(results[second].IsTool);
        Assert.Single(results[second].ProjectReferences);
        foreach (var path in projects)
        {
            var direct = await provider.GetMetadataAsync(checkout, path, CancellationToken.None);
            Assert.Equivalent(direct, results[path], strict: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    [InlineData("[]")]
    [InlineData("[{}]")]
    [InlineData("[{\"Project\":\"b\"},{\"Project\":\"a\"}]")]
    [InlineData("[{\"Project\":\"a\"},{\"Project\":\"b\"}]")]
    public async Task MetadataRejectsMissingIncompleteOrUnorderedOutputAndCleansUp(string? output)
    {
        var runner = new RecordingRunner(request =>
        {
            if (output is not null)
            {
                File.WriteAllText(TestPathUtils.PathUnder(Path.GetDirectoryName(request.Arguments[1])!, "output.json"), output);
            }
        });
        var provider = new DotNetProjectMetadataProvider(runner);
        await Assert.ThrowsAsync<PackageIndexException>(() =>
            provider.LoadMetadataAsync(_root.FullName, ["a", "b"], CancellationToken.None));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Assert.Single(runner.Commands).Arguments[1])));
    }

    [Fact]
    public void AutomaticResponseFilesAndTemplatesInterruptOrdinaryGroupsInOrder()
    {
        Write("nested/Directory.Build.rsp", "-p:MyProperty=1");
        Write("other/MSBuild.rsp", "-p:MyProperty=2");
        string[] paths = ["a", "b", "nested/inner/c", "nested/d", "other/e", "f", "g", "template", "h"];
        var groups = PackageProjectBatch.Group(_root.FullName, paths, path => path == "template" ? null : path);
        Assert.Equal(["a,b", "nested/inner/c", "nested/d", "other/e", "f,g", "template", "h"],
            groups.Select(group => string.Join(',', group)));
    }

    [Fact]
    public void PackBatchesRespectTheInvocationLimitAndKeepTheFinalSingleton()
    {
        var paths = Enumerable.Range(0, 21).Select(i => $"p{i}.csproj").ToArray();
        var batches = PackageProjectBatch.Group(_root.FullName, paths, path => path, PackageProjectBatch.PackLimit).ToArray();
        Assert.Equal([10, 10, 1], batches.Select(batch => batch.Count));
        Assert.Equal(paths, batches.SelectMany(batch => batch));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PackageProjectBatch.Group(_root.FullName, paths, path => path, limit: 0).ToArray());
    }

    [Fact]
    public void NoBuildPacksKeepResponseFilesOnTheirEntryProjectsAndBatchAdjacentOutputs()
    {
        var scratch = Directory.CreateDirectory(TestPathUtils.PathUnder(_root.FullName, "scratch")).FullName;
        Write("custom/MSBuild.rsp", "-p:Scope=entry");
        Write("inherited/Directory.Build.rsp", "-p:Scope=subtree");
        string[] projects = ["a.csproj", "b.csproj", "custom/c.csproj", "inherited/deep/d.csproj", "e.csproj", "f.csproj"];

        var commands = PackageProjectBatch.PrepareNoBuildPacks(_root.FullName, scratch, projects).ToArray();

        Assert.Equal(4, commands.Length);
        Assert.NotEqual(commands[0][1], commands[3][1]);
        AssertDriver(commands[0], projects[..2]);
        Assert.Equal(["pack", TestPathUtils.PathUnder(_root.FullName, projects[2]), "--no-build", "--no-restore"], commands[1]);
        Assert.Equal(["pack", TestPathUtils.PathUnder(_root.FullName, projects[3]), "--no-build", "--no-restore"], commands[2]);
        AssertDriver(commands[3], projects[4..]);

        void AssertDriver(string[] command, string[] entries)
        {
            var project = command[1];
            Assert.Equal(scratch, Path.GetDirectoryName(project));
            Assert.Equal(["pack", project, "--no-build", "--no-restore", "-noAutoResponse"], command);
            var driver = XElement.Load(project);
            Assert.Equal("Pack", (string?)Assert.Single(driver.Elements("Target")).Attribute("Name"));
            Assert.Equal(entries.Select(entry => TestPathUtils.PathUnder(_root.FullName, entry)),
                driver.Descendants("_PackProject").Select(item => Uri.UnescapeDataString(item.Attribute("Include")!.Value)));
        }
    }

    [Fact]
    public void PackDriverPreservesLiteralItemPaths()
    {
        string[] projects = ["A & B/%20;$(Name),@('x')/A.csproj", "B.csproj"];
        var driver = XElement.Parse(PackageProjectBatch.PackDriver(_root.FullName, projects));
        Assert.Equal(projects.Select(path => TestPathUtils.PathUnder(_root.FullName, path)),
            driver.Descendants("_PackProject").Select(item => Uri.UnescapeDataString(item.Attribute("Include")!.Value)));
    }

    [Fact]
    public async Task PackDriverPassesGlobalPropertiesInOrderAndStopsAtFirstFailure()
    {
        const string target = """
            <Project>
              <Target Name="Pack">
                <WriteLinesToFile File="observed.txt"
                                  Lines="$(MSBuildProjectName)|$(Configuration)|$(PackageVersion)|$(NoBuild)|$(FixtureMode)" />
                <Error Condition="'$(MSBuildProjectName)' == 'bad'" Text="expected pack failure" />
              </Target>
            </Project>
            """;
        string[] projects = ["one & two.proj", "bad.proj", "last.proj"];
        foreach (var project in projects)
        {
            Write(project, target);
        }

        Write("driver.proj", PackageProjectBatch.PackDriver(_root.FullName, projects,
            projectProperties: project => project == "one & two.proj" ? "FixtureMode=isolated" : null));
        var request = new CommandRunRequest("dotnet",
            ["pack", "driver.proj", "--configuration", "Release", "--no-build", "--no-restore", "/p:PackageVersion=1.2.3"],
            _root.FullName, "dotnet pack", "fixture", "pack", "packing", 30_000, IncludeStandardOutputOnFailure: true);

        var error = await Assert.ThrowsAsync<PackageIndexException>(() =>
            new ProcessCommandRunner().RunAsync(request, CancellationToken.None));
        Assert.Contains("expected pack failure", error.Message, StringComparison.Ordinal);
        Assert.Equal(["one & two|Release|1.2.3|true|isolated", "bad|Release|1.2.3|true|"],
            await File.ReadAllLinesAsync(TestPathUtils.PathUnder(_root.FullName, "observed.txt")));
    }

    private void Write(string relative, string contents) => Write(_root.FullName, relative, contents);

    private static void Write(string root, string relative, string contents)
    {
        var file = TestPathUtils.PathUnder(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, contents);
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class RecordingRunner(Action<CommandRunRequest>? respond = null) : ICommandRunner
    {
        internal List<CommandRunRequest> Commands { get; } = [];

        public Task<CommandRunResult> RunAsync(CommandRunRequest request, CancellationToken cancellationToken)
        {
            Commands.Add(request);
            if (respond is null)
            {
                return new ProcessCommandRunner().RunAsync(request, cancellationToken);
            }

            respond(request);
            return Task.FromResult(new CommandRunResult("", ""));
        }
    }
}
