extern alias LikeC4Tasks;

using FakeItEasy;
using Microsoft.Build.Framework;
using BuildAppSurfaceDocsLikeC4Task = LikeC4Tasks::ForgeTrust.AppSurface.Docs.LikeC4.Tasks.BuildAppSurfaceDocsLikeC4Task;
using TaskItem = Microsoft.Build.Utilities.TaskItem;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsLikeC4BuildTaskTests : IDisposable
{
    private readonly DirectoryInfo _workspace = Directory.CreateTempSubdirectory("appsurface-likec4-build-test-");
    private readonly IBuildEngine _engine = A.Fake<IBuildEngine>();

    [Fact]
    public void RegistersTheManifestAndAssetsForBuildAndPublish()
    {
        var task = CreateTask(
            """
            const request = readRequest()
            if (request.packageVersion !== '0.9.0-test' ||
                request.projects[0].name !== 'sample' ||
                request.projects[0].project !== 'main') {
              throw new Error('unexpected build request')
            }
            writeManifest({ generationDirectory: 'generation', files: [{ path: 'viewer.js' }] })
            writeFileSync(join(generation, 'viewer.js'), 'export const built = true')
            console.log('Test generator created a manifest')
            """);

        Assert.True(task.Execute());
        A.CallTo(() => _engine.LogErrorEvent(A<BuildErrorEventArgs>._)).MustNotHaveHappened();
        var manifest = Assert.Single(task.GeneratedContent, item => item.ItemSpec.EndsWith("manifest.json", StringComparison.Ordinal));
        Assert.Equal("appsurface-docs/likec4/manifest.json", manifest.GetMetadata("TargetPath"));
        var viewer = Assert.Single(task.GeneratedContent, item => item.ItemSpec.EndsWith("viewer.js", StringComparison.Ordinal));
        Assert.EndsWith("/viewer.js", viewer.GetMetadata("TargetPath"), StringComparison.Ordinal);
        Assert.All(task.GeneratedContent, item =>
        {
            Assert.Equal("PreserveNewest", item.GetMetadata("CopyToOutputDirectory"));
            Assert.Equal("PreserveNewest", item.GetMetadata("CopyToPublishDirectory"));
            Assert.Equal("false", item.GetMetadata("Pack"));
        });
        AssertNoPendingRequests(task);
    }

    [Fact]
    public void RegistersItsSnapshotWhenAnotherBuildChangesTheCurrentManifest()
    {
        var task = CreateTask(
            """
            writeManifest({ generationDirectory: 'generation', files: [{ path: 'viewer.js' }] })
            writeFileSync(join(generation, 'viewer.js'), 'export const built = true')
            writeFileSync(join(outputRoot, 'manifest.json'), JSON.stringify({ generationDirectory: 'other', files: [] }))
            """);

        Assert.True(task.Execute());
        var manifest = Assert.Single(task.GeneratedContent, item => item.ItemSpec.EndsWith("manifest.json", StringComparison.Ordinal));
        Assert.Equal(TestPathUtils.PathUnder(task.OutputRoot, "generation", "manifest.json"), manifest.ItemSpec);
        Assert.Equal("appsurface-docs/likec4/manifest.json", manifest.GetMetadata("TargetPath"));
        AssertNoPendingRequests(task);
    }

    [Theory]
    [InlineData("", "manifest")]
    [InlineData("writeManifest({ generationDirectory: '', files: [] })", "generation directory")]
    [InlineData("writeManifest({ generationDirectory: 'generation', files: [{ path: '' }] })", "relative path")]
    [InlineData("writeManifest({ generationDirectory: 'generation', files: [{ path: 'missing.js' }] })", "missing")]
    [InlineData("writeManifest({ generationDirectory: '/generation', files: [] })", "rooted")]
    [InlineData("writeManifest({ generationDirectory: 'generation', files: [{ path: '/escape.js' }] })", "rooted")]
    [InlineData("writeManifest({ generationDirectory: 'generation', files: [{ path: '../escape.js' }] })", "parent traversal")]
    public void RejectsMissingOrIncompleteGeneratorOutput(string script, string diagnostic)
    {
        var task = CreateTask(script);

        Assert.False(task.Execute());
        Assert.Empty(task.GeneratedContent);
        AssertDiagnostic(diagnostic);
        AssertNoPendingRequests(task);
    }

    [Theory]
    [InlineData("writeFileSync(resultPath, '{')")]
    [InlineData("writeManifest({ generationDirectory: 'generation' })")]
    public void ReportsMalformedJsonOrMissingManifestPropertiesAsBuildErrors(string script)
    {
        var task = CreateTask(script);

        Assert.False(task.Execute());
        Assert.Empty(task.GeneratedContent);
        A.CallTo(() => _engine.LogErrorEvent(A<BuildErrorEventArgs>._)).MustHaveHappenedOnceExactly();
        AssertNoPendingRequests(task);
    }

    [Fact]
    public void PropagatesUnexpectedTaskFailures()
    {
        var task = CreateTask(string.Empty);
        var project = A.Fake<ITaskItem>();
        var failure = new InvalidProgramException("unexpected task failure");
        A.CallTo(() => project.ItemSpec).Throws(failure);
        task.Projects = [project];

        Assert.Same(failure, Assert.Throws<InvalidProgramException>(() => task.Execute()));
        A.CallTo(() => _engine.LogErrorEvent(A<BuildErrorEventArgs>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4_200)]
    public void ReportsTheGeneratorFailure(int leadingCharacters)
    {
        var task = CreateTask($"""
            process.stderr.write('x'.repeat({leadingCharacters}) + 'actionable diagnostic')
            process.exitCode = 4
            """);

        Assert.False(task.Execute());
        Assert.Empty(task.GeneratedContent);
        AssertDiagnostic("ASLC4B003");
        AssertDiagnostic("actionable diagnostic");
        AssertNoPendingRequests(task);
    }

    [Fact]
    public void ReportsMissingNodeAndCleansTheBuildRequest()
    {
        var task = CreateTask(string.Empty);
        task.NodePath = TestPathUtils.PathUnder(_workspace.FullName, "missing-node");

        Assert.False(task.Execute());
        AssertDiagnostic("ASLC4B001");
        AssertNoPendingRequests(task);
    }

    [Fact]
    public async Task CancelsAnActiveGeneratorAndCleansTheBuildRequest()
    {
        var marker = TestPathUtils.PathUnder(_workspace.FullName, "started");
        var task = CreateTask("""
            writeFileSync(join(process.cwd(), 'started'), '')
            setInterval(() => {}, 500)
            """);
        var result = Task.Run(task.Execute);
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!File.Exists(marker))
            {
                await Task.Delay(25, wait.Token);
            }

            task.Cancel();
            Assert.False(await result.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Empty(task.GeneratedContent);
            AssertNoPendingRequests(task);
        }
        finally
        {
            task.Cancel();
            await result.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void ReportsAStalledGeneratorAndCleansTheBuildRequest()
    {
        var task = CreateTask("setInterval(() => {}, 500)", TimeSpan.FromSeconds(1));

        Assert.False(task.Execute());
        AssertDiagnostic("ASLC4B002");
        AssertNoPendingRequests(task);
    }

    private BuildAppSurfaceDocsLikeC4Task CreateTask(string script, TimeSpan? timeout = null)
    {
        var root = _workspace.FullName;
        var assets = TestPathUtils.PathUnder(root, "assets");
        var scripts = TestPathUtils.PathUnder(assets, "scripts");
        Directory.CreateDirectory(scripts);
        File.WriteAllText(
            TestPathUtils.PathUnder(scripts, "build.mjs"),
            """
            import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
            import { join } from 'node:path'
            function readRequest() {
              return JSON.parse(readFileSync(process.argv[3], 'utf8'))
            }
            const { outputRoot, resultPath } = readRequest()
            const generation = join(outputRoot, 'generation')
            mkdirSync(generation, { recursive: true })
            function writeManifest(manifest) {
              writeFileSync(join(generation, 'manifest.json'), JSON.stringify(manifest))
              writeFileSync(resultPath, JSON.stringify({ generationDirectory: manifest.generationDirectory }))
            }
            """ + Environment.NewLine + script);
        var model = new TaskItem("model");
        model.SetMetadata("Name", "sample");
        model.SetMetadata("Project", "main");
        return new BuildAppSurfaceDocsLikeC4Task
        {
            GenerationTimeout = timeout ?? TimeSpan.FromMinutes(30),
            ProjectDirectory = root,
            OutputRoot = TestPathUtils.PathUnder(root, "output"),
            CacheRoot = TestPathUtils.PathUnder(root, "cache"),
            AssetsDirectory = assets,
            PackageVersion = "0.9.0-test",
            Configuration = "Release",
            TargetFramework = "net10.0",
            PublishedManifestPath = "appsurface-docs/likec4/manifest.json",
            Projects = [model],
            BuildEngine = _engine
        };
    }

    private void AssertDiagnostic(string text) =>
        A.CallTo(() => _engine.LogErrorEvent(
            A<BuildErrorEventArgs>.That.Matches(error => error.Message != null
                && error.Message.Contains(text, StringComparison.OrdinalIgnoreCase))))
            .MustHaveHappened();

    private static void AssertNoPendingRequests(BuildAppSurfaceDocsLikeC4Task task)
    {
        var directory = TestPathUtils.PathUnder(task.OutputRoot, ".requests");
        if (Directory.Exists(directory))
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        }
    }

    public void Dispose() => _workspace.Delete(recursive: true);
}
