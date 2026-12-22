extern alias TailwindTasks;

using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using CliWrap;
using CliWrap.Buffered;
using ForgeTrust.AppSurface.Web.Tailwind.Internal;
using TailwindBuildTask = TailwindTasks::ForgeTrust.AppSurface.Web.Tailwind.Tasks.RunTailwindBuildTask;

namespace ForgeTrust.AppSurface.Web.Tailwind.Tests;

/// <summary>
/// Verifies the host-scoped Tailwind package contract and MSBuild-task integration.
/// </summary>
public sealed class TailwindBuildTargetsTests : IDisposable
{
    private readonly string _tempRoot = Path.Join(Path.GetTempPath(), "tailwind-build-targets-tests-" + Guid.NewGuid().ToString("N"));

    public TailwindBuildTargetsTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void TailwindProject_DoesNotReferenceRuntimeCompanionProjects()
    {
        var document = XDocument.Load(GetTailwindProjectPath());
        var references = document.Descendants("ProjectReference")
            .Select(static element => (string?)element.Attribute("Include"))
            .Where(static include => include is not null)
            .ToArray();

        Assert.DoesNotContain(references, static include => include!.Contains("Tailwind.Runtime.", StringComparison.Ordinal));
    }

    [Fact]
    public void Targets_PassThePackedReleaseManifestToTheBuildTask()
    {
        var targets = File.ReadAllText(GetTailwindTargetsPath());

        Assert.Contains("tailwind.release.json", targets, StringComparison.Ordinal);
        Assert.Contains("TailwindReleaseManifestPath=\"$(_TailwindReleaseManifest)\"", targets, StringComparison.Ordinal);
        Assert.Contains("$(_TailwindVersionFile);$(_TailwindReleaseManifest)", targets, StringComparison.Ordinal);
        Assert.DoesNotContain("TailwindRuntimeBinaryResolutionEnabled", targets, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SourceTargets_AndPackage_UseEvaluatedTaskOutputs()
    {
        SkipWhenWindows();
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var tailwindProject = GetTailwindProjectPath();
        var sourceProject = TestPathUtils.PathUnder(_tempRoot, "TailwindConsumer.csproj");
        var input = TestPathUtils.PathUnder(_tempRoot, "wwwroot", "css", "app.css");
        var marker = TestPathUtils.PathUnder(_tempRoot, "tailwind-invoked.txt");
        var cli = await CreateExecutableStubAsync(_tempRoot, marker, exitCode: 0);
        Directory.CreateDirectory(Path.GetDirectoryName(input)!);
        await File.WriteAllTextAsync(input, "@import \"tailwindcss\";");
        new XDocument(new XElement("Project",
            new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup",
                new XElement("TargetFramework", "net10.0"),
                new XElement("TailwindCliPath", cli)),
            new XElement("Import", new XAttribute("Project", GetTailwindTargetsPath()))))
            .Save(sourceProject);

        var artifactsPath = TestPathUtils.PathUnder(_tempRoot, "isolated-artifacts");
        var layout = $"-property:ArtifactsPath={artifactsPath}";
        const string pivot = "-property:ArtifactsPivots=tailwind-source-proof";
        await RunSourceTaskCommandAsync(repository, ["restore", tailwindProject, "--locked-mode", layout, pivot]);

        var taskOutputDirectory = TestPathUtils.PathUnder(artifactsPath, "bin", "ForgeTrust.AppSurface.Web.Tailwind.Tasks",
            "tailwind-source-proof");
        Directory.CreateDirectory(taskOutputDirectory);
        var unrelatedAssembly = TestPathUtils.PathUnder(taskOutputDirectory, "Unrelated.dll");
        await File.WriteAllTextAsync(unrelatedAssembly, "stale output");

        await RunSourceTaskCommandAsync(repository, [
            "msbuild", sourceProject, "-nologo", "-nodeReuse:false", "-target:RunTailwindBuild",
            "-property:Configuration=Release", layout, pivot]);

        Assert.True(File.Exists(marker), "The source-built MSBuild task did not run the supplied Tailwind CLI.");
        var taskOutput = TestPathUtils.PathUnder(artifactsPath, "bin", "ForgeTrust.AppSurface.Web.Tailwind.Tasks",
            "tailwind-source-proof", "ForgeTrust.AppSurface.Web.Tailwind.Tasks.dll");
        Assert.True(File.Exists(taskOutput), $"The source task did not build to {taskOutput}.");
        Assert.True(File.Exists(unrelatedAssembly), "The unrelated DLL must remain in the source output to exercise staging.");

        var stageRoot = TestPathUtils.PathUnder(artifactsPath, "obj", "TailwindConsumer",
            "appsurface-tailwind-tasks", "TailwindConsumer", "Release", "net10.0");
        Assert.True(File.Exists(TestPathUtils.PathUnder(stageRoot, "ForgeTrust.AppSurface.Web.Tailwind.Tasks.dll")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(stageRoot, "CliWrap.dll")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(stageRoot, "ForgeTrust.AppSurface.Web.Tailwind.Tasks.deps.json")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(stageRoot, "Unrelated.dll")));

        // The task runs on the build host. Only its staging path should follow the consumer RID.
        await RunSourceTaskCommandAsync(repository, [
            "msbuild", sourceProject, "-nologo", "-nodeReuse:false", "-target:BuildTailwindSourceTaskAssembly",
            "-property:Configuration=Release", "-property:RuntimeIdentifier=linux-x64", layout, pivot]);
        Assert.True(File.Exists(TestPathUtils.PathUnder(stageRoot, "linux-x64", "ForgeTrust.AppSurface.Web.Tailwind.Tasks.dll")));

        var packageDirectory = TestPathUtils.PathUnder(_tempRoot, "packages");
        await RunSourceTaskCommandAsync(repository, [
            "pack", tailwindProject, "--no-restore", "-c", "Release", "--output", packageDirectory, layout, pivot]);
        AssertPackageTaskFiles(packageDirectory, stageRoot);

        var noBuildPackageDirectory = TestPathUtils.PathUnder(_tempRoot, "no-build-packages");
        await RunSourceTaskCommandAsync(repository, [
            "pack", tailwindProject, "--no-build", "-c", "Release", "--output", noBuildPackageDirectory, layout, pivot]);
        AssertPackageTaskFiles(noBuildPackageDirectory, stageRoot);
        Assert.True(File.Exists(unrelatedAssembly), "Packing must leave the unrelated output in place to verify its exclusion.");

        File.Delete(marker);
        await RunSourceTaskCommandAsync(repository, [
            "msbuild", sourceProject, "-nologo", "-nodeReuse:false", "-target:RunTailwindBuild",
            "-property:Configuration=Release", "-property:NoBuild=true", layout, pivot]);

        Assert.False(File.Exists(marker), "No-build packaging must reuse Tailwind output without running the task.");
    }

    private static void AssertPackageTaskFiles(string packageDirectory, string stageRoot)
    {
        var package = Assert.Single(Directory.GetFiles(packageDirectory, "*.nupkg"));
        using var archive = ZipFile.OpenRead(package);
        var taskEntries = archive.Entries
            .Where(entry => entry.FullName.StartsWith("build/tasks/", StringComparison.Ordinal) && entry.Name.Length > 0)
            .ToDictionary(entry => entry.FullName["build/tasks/".Length..], StringComparer.Ordinal);
        var stagedFiles = Directory.GetFiles(stageRoot);
        var stagedNames = stagedFiles.Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();

        Assert.Contains("ForgeTrust.AppSurface.Web.Tailwind.Tasks.dll", stagedNames);
        Assert.Contains("ForgeTrust.AppSurface.Web.Tailwind.Tasks.deps.json", stagedNames);
        Assert.Contains("CliWrap.dll", stagedNames);
        Assert.DoesNotContain("Unrelated.dll", taskEntries.Keys);
        Assert.Equal(stagedNames, taskEntries.Keys.Order(StringComparer.Ordinal).ToArray());
        foreach (var stagedFile in stagedFiles)
        {
            using var entry = taskEntries[Path.GetFileName(stagedFile)].Open();
            using var contents = new MemoryStream();
            entry.CopyTo(contents);
            Assert.Equal(File.ReadAllBytes(stagedFile), contents.ToArray());
        }
    }

    private static async Task RunSourceTaskCommandAsync(string repository, string[] arguments)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var result = await Cli.Wrap("dotnet")
            .WithWorkingDirectory(repository)
            .WithArguments(arguments)
            // Reused MSBuild nodes can keep the redirected pipes open after dotnet exits.
            .WithEnvironmentVariables(environment => environment.Set("MSBUILDDISABLENODEREUSE", "1"))
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(timeout.Token);
        Assert.True(result.ExitCode == 0, $"dotnet exited with {result.ExitCode}.{Environment.NewLine}{result.StandardOutput}{Environment.NewLine}{result.StandardError}");
    }

    [Theory]
    [InlineData("linux-x64")]
    [InlineData("linux-arm64")]
    [InlineData("osx-x64")]
    [InlineData("osx-arm64")]
    [InlineData("win-x64")]
    public async Task RuntimePackaging_DoesNotReadOrWriteTheAppBuildCache(string rid)
    {
        var manifest = TailwindReleaseManifest.LoadFromFile(GetReleaseManifestPath());
        var binaryName = manifest.GetAsset(rid).BinaryName;
        var cacheRoot = Path.Join(_tempRoot, "shared-root");
        var appBinary = TailwindDownloadCache.GetRuntimeBinaryPath(cacheRoot, manifest.Version, rid, binaryName);
        var packageBinary = TailwindDownloadCache.GetRuntimeBinaryPath(
            Path.Join(cacheRoot, "runtime-packages"), manifest.Version, rid, binaryName);
        var payload = "runtime package cache isolation"u8.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        foreach (var binary in new[] { appBinary, packageBinary })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
            await File.WriteAllBytesAsync(binary, payload);
            await File.WriteAllTextAsync(Path.Join(Path.GetDirectoryName(binary)!, "sha256sums.txt"), $"{digest}  {binaryName}\n");
        }

        // Keep the app cache entry busy while verifying that packaging uses only its own files.
        await using var heldAppBinary = new FileStream(appBinary, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var runtimeProject = Path.Join(Path.GetDirectoryName(GetTailwindProjectPath())!, "runtimes",
            $"ForgeTrust.AppSurface.Web.Tailwind.Runtime.{rid}.csproj");
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[]
        {
            "msbuild", runtimeProject, "-nologo", "-target:ResolveTailwindBinary",
            $"-property:TailwindDownloadCacheRoot={cacheRoot}",
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, $"Runtime cache isolation failed: {await output}\n{await error}");
            Assert.Equal(payload, await File.ReadAllBytesAsync(packageBinary));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    /// <summary>
    /// The path policy check builds Debug and Release at once. When both downloaded straight to the cached path, the
    /// build that lost the race deleted the other's file or read it half written.
    /// </summary>
    [Fact]
    public async Task RuntimePackaging_ConcurrentBuildsCanFillTheSameEmptyCache()
    {
        const string rid = "linux-x64";
        var manifest = TailwindReleaseManifest.LoadFromFile(GetReleaseManifestPath());
        var binaryName = manifest.GetAsset(rid).BinaryName;
        var cacheRoot = TestPathUtils.PathUnder(_tempRoot, "shared-root");
        var payload = new byte[4 * 1024 * 1024];
        new Random(1).NextBytes(payload);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var server = new RuntimeReleaseServer(binaryName, payload, expectedDownloads: 2, timeout.Token);

        var builds = await Task.WhenAll(
            ResolveRuntimeBinaryAsync(rid, cacheRoot, "Debug", server.BaseUrl, timeout.Token),
            ResolveRuntimeBinaryAsync(rid, cacheRoot, "Release", server.BaseUrl, timeout.Token));

        Assert.All(builds, build => Assert.True(build.ExitCode == 0, build.StandardOutput + build.StandardError));
        Assert.Equal(2, server.BinaryDownloads);
        var packageBinary = TailwindDownloadCache.GetRuntimeBinaryPath(
            TestPathUtils.PathUnder(cacheRoot, "runtime-packages"), manifest.Version, rid, binaryName);
        Assert.Equal(payload, await File.ReadAllBytesAsync(packageBinary));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(packageBinary)!));
    }

    [Fact]
    public async Task RuntimePackaging_FailedDownloadLeavesNoStagedFiles()
    {
        const string rid = "linux-x64";
        var manifest = TailwindReleaseManifest.LoadFromFile(GetReleaseManifestPath());
        var cacheRoot = TestPathUtils.PathUnder(_tempRoot, "shared-root");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        // The server publishes a checksum for the binary but answers 404 for the binary itself.
        await using var server = new RuntimeReleaseServer(manifest.GetAsset(rid).BinaryName, payload: null, expectedDownloads: 1, timeout.Token);

        var build = await ResolveRuntimeBinaryAsync(rid, cacheRoot, "Release", server.BaseUrl, timeout.Token);

        Assert.NotEqual(0, build.ExitCode);
        Assert.Contains("MSB3923", build.StandardOutput, StringComparison.Ordinal);
        var cacheDirectory = Path.GetDirectoryName(TailwindDownloadCache.GetRuntimeBinaryPath(
            TestPathUtils.PathUnder(cacheRoot, "runtime-packages"), manifest.Version, rid, manifest.GetAsset(rid).BinaryName))!;
        Assert.Equal([TestPathUtils.PathUnder(cacheDirectory, "sha256sums.txt")], Directory.GetFileSystemEntries(cacheDirectory));
    }

    private static async Task<BufferedCommandResult> ResolveRuntimeBinaryAsync(
        string rid, string cacheRoot, string configuration, string baseUrl, CancellationToken cancellationToken) =>
        await Cli.Wrap("dotnet")
            .WithArguments([
                "msbuild",
                TestPathUtils.PathUnder(Path.GetDirectoryName(GetTailwindProjectPath())!, "runtimes",
                    $"ForgeTrust.AppSurface.Web.Tailwind.Runtime.{rid}.csproj"),
                "-nologo", "-target:ResolveTailwindBinary", $"-property:Configuration={configuration}",
                $"-property:TailwindDownloadCacheRoot={cacheRoot}", $"-property:TailwindBaseUrl={baseUrl}",
                "-property:TailwindDownloadRetries=0",
            ])
            .WithEnvironmentVariables(environment => environment.Set("MSBUILDDISABLENODEREUSE", "1"))
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(cancellationToken);

    /// <summary>Serves a Tailwind release from a loopback port and holds every binary response until all builds have asked.</summary>
    private sealed class RuntimeReleaseServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly TaskCompletionSource _allRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _lifetime;
        private readonly string _binaryName;
        private readonly byte[]? _payload;
        private readonly int _expectedDownloads;
        private readonly Task _accepting;
        private int _binaryDownloads;

        /// <param name="binaryName">Release asset name listed in the checksum file.</param>
        /// <param name="payload">Asset contents, or null to answer the asset request with 404.</param>
        /// <param name="expectedDownloads">Asset requests to wait for before answering any of them.</param>
        /// <param name="cancellationToken">Bounds the wait for those requests.</param>
        public RuntimeReleaseServer(string binaryName, byte[]? payload, int expectedDownloads, CancellationToken cancellationToken)
        {
            _binaryName = binaryName;
            _payload = payload;
            _expectedDownloads = expectedDownloads;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _listener.Start();
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _accepting = AcceptAsync();
        }

        public string BaseUrl { get; }

        public int BinaryDownloads => Volatile.Read(ref _binaryDownloads);

        public async ValueTask DisposeAsync()
        {
            await _lifetime.CancelAsync();
            _listener.Stop();
            await _accepting;
            _lifetime.Dispose();
        }

        private async Task AcceptAsync()
        {
            var responses = new List<Task>();
            try
            {
                while (true)
                    responses.Add(RespondAsync(await _listener.AcceptTcpClientAsync(_lifetime.Token)));
            }
            catch (OperationCanceledException)
            {
                await Task.WhenAll(responses);
            }
        }

        private async Task RespondAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var request = await reader.ReadLineAsync(_lifetime.Token) ?? "";
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync(_lifetime.Token)))
                    {
                    }

                    var body = request.Contains("sha256sums.txt", StringComparison.Ordinal)
                        ? Encoding.ASCII.GetBytes($"{Convert.ToHexString(SHA256.HashData(_payload ?? []))}  {_binaryName}\n")
                        : await ReadBinaryAsync();
                    var status = body is null ? "404 Not Found" : "200 OK";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {status}\r\nContent-Length: {body?.Length ?? 0}\r\nConnection: close\r\n\r\n"), _lifetime.Token);
                    await stream.WriteAsync(body ?? [], _lifetime.Token);
                }
                catch (Exception exception) when (exception is IOException or OperationCanceledException)
                {
                    // The build that made this request has ended; its exit code reports the outcome.
                }
            }
        }

        private async Task<byte[]?> ReadBinaryAsync()
        {
            if (Interlocked.Increment(ref _binaryDownloads) >= _expectedDownloads)
                _allRequested.TrySetResult();
            await _allRequested.Task.WaitAsync(_lifetime.Token);
            return _payload;
        }
    }

    [Fact]
    public async Task RunTailwindBuildTask_UsesExplicitPathWithoutAReleaseManifest()
    {
        SkipWhenWindows();

        var projectDirectory = Path.Join(_tempRoot, "explicit");
        var markerPath = Path.Join(projectDirectory, "marker");
        var cliPath = await CreateExecutableStubAsync(projectDirectory, markerPath, exitCode: 0);
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task => task.TailwindCliPath = cliPath);

        var result = task.Execute();

        Assert.True(result);
        Assert.True(File.Exists(markerPath));
        Assert.Empty(buildEngine.Errors);
    }

    [Fact]
    public async Task RunTailwindBuildTask_UsesExplicitPathBeforeLoadingAnInvalidReleaseManifest()
    {
        SkipWhenWindows();

        var projectDirectory = Path.Join(_tempRoot, "explicit-invalid-manifest");
        var markerPath = Path.Join(projectDirectory, "marker");
        var cliPath = await CreateExecutableStubAsync(projectDirectory, markerPath, exitCode: 0);
        var invalidManifestPath = Path.Join(projectDirectory, "invalid.release.json");
        await File.WriteAllTextAsync(invalidManifestPath, "{");
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task =>
        {
            task.TailwindCliPath = cliPath;
            task.TailwindReleaseManifestPath = invalidManifestPath;
        });

        var result = task.Execute();

        Assert.True(result);
        Assert.True(File.Exists(markerPath));
        Assert.Empty(buildEngine.Errors);
    }

    [Fact]
    public void RunTailwindBuildTask_ReportsAstw003ForMissingExplicitPath()
    {
        var projectDirectory = Path.Join(_tempRoot, "missing-explicit");
        Directory.CreateDirectory(projectDirectory);
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task => task.TailwindCliPath = "tools/missing-tailwindcss");

        var result = task.Execute();

        Assert.False(result);
        Assert.Contains(buildEngine.Errors, error => error.Message?.Contains("ASTW003", StringComparison.Ordinal) is true);
    }

    [Fact]
    public void RunTailwindBuildTask_ReportsAstw001ForUnsupportedHostWithoutExplicitPath()
    {
        var projectDirectory = Path.Join(_tempRoot, "unsupported-host");
        Directory.CreateDirectory(projectDirectory);
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task =>
        {
            task.TailwindReleaseManifestPath = GetReleaseManifestPath();
            task.TailwindVersion = "4.1.18";
            task.TailwindTargetRid = "unknown";
        });

        var result = task.Execute();

        Assert.False(result);
        Assert.Contains(buildEngine.Errors, error => error.Message?.Contains("ASTW001", StringComparison.Ordinal) is true);
    }

    [Fact]
    public void RunTailwindBuildTask_ReportsAstw002ForMissingVersion()
    {
        var projectDirectory = Path.Join(_tempRoot, "missing-version");
        Directory.CreateDirectory(projectDirectory);
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task =>
        {
            task.TailwindReleaseManifestPath = GetReleaseManifestPath();
            task.TailwindTargetRid = "linux-x64";
        });

        var result = task.Execute();

        Assert.False(result);
        Assert.Contains(buildEngine.Errors, error => error.Message?.Contains("ASTW002", StringComparison.Ordinal) is true);
    }

    [Fact]
    public void RunTailwindBuildTask_ReportsAstw012ForInvalidVersionBeforeNetworkWork()
    {
        var projectDirectory = Path.Join(_tempRoot, "invalid-version");
        Directory.CreateDirectory(projectDirectory);
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task =>
        {
            task.TailwindReleaseManifestPath = GetReleaseManifestPath();
            task.TailwindVersion = "4.1.18-preview";
            task.TailwindTargetRid = "linux-x64";
        });

        var result = task.Execute();

        Assert.False(result);
        Assert.Contains(buildEngine.Errors, error => error.Message?.Contains("ASTW012", StringComparison.Ordinal) is true);
        Assert.DoesNotContain(Directory.EnumerateFiles(projectDirectory, "*.partial-*", SearchOption.AllDirectories), static _ => true);
    }

    [Fact]
    public async Task RunTailwindBuildTask_ReportsAstw006ForNonZeroExplicitCliExit()
    {
        SkipWhenWindows();

        var projectDirectory = Path.Join(_tempRoot, "non-zero-exit");
        var markerPath = Path.Join(projectDirectory, "marker");
        var cliPath = await CreateExecutableStubAsync(projectDirectory, markerPath, exitCode: 1);
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task => task.TailwindCliPath = cliPath);

        var result = task.Execute();

        Assert.False(result);
        Assert.True(File.Exists(markerPath));
        Assert.Contains(buildEngine.Errors, error => error.Message?.Contains("ASTW006", StringComparison.Ordinal) is true);
    }

    [Fact]
    public async Task RunTailwindBuildTask_ReportsClassifiedOutputAndCapturedStderrForANonZeroExit()
    {
        SkipWhenWindows();

        var projectDirectory = Path.Join(_tempRoot, "stderr-classification");
        var cliPath = await CreateOutputStubAsync(projectDirectory);
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task => task.TailwindCliPath = cliPath);

        var result = task.Execute();

        Assert.False(result);
        Assert.Contains(buildEngine.Messages, message => message.Message?.Contains("≈ tailwindcss v4.1.18", StringComparison.Ordinal) is true);
        Assert.Contains(buildEngine.Messages, message => message.Message?.Contains("Done in 34ms", StringComparison.Ordinal) is true);
        Assert.Contains(buildEngine.Warnings, warning => warning.Message?.Contains("Error: boom", StringComparison.Ordinal) is true);
        Assert.Contains(buildEngine.Errors, error => error.Message?.Contains("Captured stderr tail:", StringComparison.Ordinal) is true);
    }

    [Fact]
    public async Task RunTailwindBuildTask_ReportsAstw005WhenAnExplicitCliCannotStart()
    {
        SkipWhenWindows();

        var projectDirectory = Path.Join(_tempRoot, "process-start");
        var toolDirectory = Path.Join(projectDirectory, "tools");
        Directory.CreateDirectory(toolDirectory);
        var cliPath = Path.Join(toolDirectory, "tailwindcss");
        await File.WriteAllTextAsync(cliPath, "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(cliPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task => task.TailwindCliPath = cliPath);

        var result = task.Execute();

        Assert.False(result);
        Assert.Contains(buildEngine.Errors, error => error.Message?.Contains("ASTW005", StringComparison.Ordinal) is true);
    }

    [Fact]
    public void RunTailwindBuildTask_ReportsAstw012ForMalformedReleaseManifest()
    {
        var projectDirectory = Path.Join(_tempRoot, "malformed-manifest");
        Directory.CreateDirectory(projectDirectory);
        var manifestPath = Path.Join(projectDirectory, "tailwind.release.json");
        File.WriteAllText(manifestPath, "{");
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task =>
        {
            task.TailwindReleaseManifestPath = manifestPath;
            task.TailwindVersion = "4.1.18";
            task.TailwindTargetRid = "linux-x64";
        });

        var result = task.Execute();

        Assert.False(result);
        Assert.Contains(buildEngine.Errors, error =>
            error.Message?.Contains("ASTW012", StringComparison.Ordinal) is true
            && error.Message.Contains("Classification: invalid-cache.", StringComparison.Ordinal)
            && error.Message.Contains("Safe cache identity: tailwind-4.1.18/linux-x64.", StringComparison.Ordinal));
    }

    [Fact]
    public void RunTailwindBuildTask_ReportsAstw012ForAnInvalidReleaseManifestPath()
    {
        var projectDirectory = Path.Join(_tempRoot, "invalid-manifest-path");
        Directory.CreateDirectory(projectDirectory);
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task =>
        {
            task.TailwindReleaseManifestPath = "\0";
            task.TailwindVersion = "4.1.18";
            task.TailwindTargetRid = "linux-x64";
        });

        var result = task.Execute();

        Assert.False(result);
        Assert.Contains(buildEngine.Errors, error => error.Message?.Contains("ASTW012", StringComparison.Ordinal) is true);
    }

    [Fact]
    public void RunTailwindBuildTask_ReportsAstw012WhenTheReleaseManifestIsMissing()
    {
        var projectDirectory = Path.Join(_tempRoot, "missing-manifest");
        Directory.CreateDirectory(projectDirectory);
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task =>
        {
            task.TailwindCliPath = null;
            task.TailwindReleaseManifestPath = null;
        });

        var result = task.Execute();

        Assert.False(result);
        Assert.Contains(buildEngine.Errors, error =>
            error.Message?.Contains("ASTW012", StringComparison.Ordinal) is true
            && error.Message.Contains("release manifest is missing", StringComparison.Ordinal));
    }

    [Fact]
    public void RunTailwindBuildTask_ReportsSafeCacheIdentityForClassifiedAcquisitionFailures()
    {
        var projectDirectory = Path.Join(_tempRoot, "cache-identity");
        Directory.CreateDirectory(projectDirectory);
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task =>
        {
            task.TailwindReleaseManifestPath = GetReleaseManifestPath();
            task.TailwindVersion = "4.1.18";
            task.TailwindTargetRid = "linux-x64";
            task.TailwindDownloadCacheRoot = "\0";
        });

        var result = task.Execute();

        Assert.False(result);
        Assert.Contains(buildEngine.Errors, error =>
            error.Message?.Contains("ASTW012", StringComparison.Ordinal) is true
            && error.Message.Contains("Classification: invalid-cache.", StringComparison.Ordinal)
            && error.Message.Contains("Safe cache identity: tailwind-4.1.18/linux-x64.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"schemaVersion\":1}")]
    public void RunTailwindBuildTask_ReportsClassifiedAstw012ForAnInvalidReleaseManifest(string manifestContents)
    {
        var projectDirectory = Path.Join(_tempRoot, "invalid-release-manifest");
        Directory.CreateDirectory(projectDirectory);
        var manifestPath = Path.Join(projectDirectory, "tailwind.release.json");
        File.WriteAllText(manifestPath, manifestContents);
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task =>
        {
            task.TailwindReleaseManifestPath = manifestPath;
            task.TailwindVersion = "4.1.18";
            task.TailwindTargetRid = "linux-x64";
        });

        var result = task.Execute();

        Assert.False(result);
        Assert.Contains(buildEngine.Errors, error =>
            error.Message?.Contains("ASTW012", StringComparison.Ordinal) is true
            && error.Message.Contains("Classification: invalid-cache.", StringComparison.Ordinal)
            && error.Message.Contains("Safe cache identity: tailwind-4.1.18/linux-x64.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunTailwindBuildTask_ReportsAstw007WhenCanceledWhileWaitingForTheCacheLock()
    {
        var projectDirectory = Path.Join(_tempRoot, "resolution-cancellation");
        Directory.CreateDirectory(projectDirectory);
        var manifest = TailwindReleaseManifest.LoadFromFile(GetReleaseManifestPath());
        var asset = manifest.GetAsset("linux-x64");
        var cacheRoot = Path.Join(projectDirectory, "cache");
        var cacheEntry = TailwindDownloadCache.GetRuntimeBinaryPath(cacheRoot, manifest.Version, asset.Rid, asset.BinaryName);
        Directory.CreateDirectory(Path.GetDirectoryName(cacheEntry)!);
        await using var heldLock = new FileStream(cacheEntry + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var buildEngine = new RecordingBuildEngine();
        var task = CreateTask(projectDirectory, buildEngine, configure: task =>
        {
            task.TailwindReleaseManifestPath = GetReleaseManifestPath();
            task.TailwindVersion = manifest.Version;
            task.TailwindTargetRid = asset.Rid;
            task.TailwindDownloadCacheRoot = cacheRoot;
        });

        var execution = Task.Run(task.Execute);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        task.Cancel();
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(result);
        Assert.Contains(buildEngine.Errors, error => error.Message?.Contains("ASTW007", StringComparison.Ordinal) is true);
    }

    [Fact]
    public void TailwindProject_PacksManifestAndDoesNotDeclareRuntimeCompanionDependencies()
    {
        var project = XDocument.Load(GetTailwindProjectPath());
        var manifest = Assert.Single(
            project.Descendants("None"),
            static item => string.Equals((string?)item.Attribute("Include"), "tailwind.release.json", StringComparison.Ordinal));

        Assert.Equal("true", (string?)manifest.Attribute("Pack"));
        Assert.Equal("build", (string?)manifest.Attribute("PackagePath"));
        Assert.DoesNotContain(
            project.Descendants("PackageReference").Select(static item => (string?)item.Attribute("Include")),
            static id => id?.StartsWith("ForgeTrust.AppSurface.Web.Tailwind.Runtime.", StringComparison.OrdinalIgnoreCase) is true);
    }

    private static TailwindBuildTask CreateTask(
        string projectDirectory,
        RecordingBuildEngine buildEngine,
        Action<TailwindBuildTask>? configure = null)
    {
        var task = new TailwindBuildTask
        {
            BuildEngine = buildEngine,
            ProjectDirectory = projectDirectory,
            InputPath = "wwwroot/css/app.css",
            OutputPath = "wwwroot/css/site.gen.css",
            TargetsDirectory = projectDirectory,
            TailwindDownloadCacheRoot = Path.Join(projectDirectory, "cache")
        };
        configure?.Invoke(task);
        return task;
    }

    private static async Task<string> CreateExecutableStubAsync(string projectDirectory, string markerPath, int exitCode)
    {
        var toolDirectory = Path.Join(projectDirectory, "tools");
        Directory.CreateDirectory(toolDirectory);
        var path = Path.Join(toolDirectory, "tailwindcss");
        await File.WriteAllTextAsync(path, $"#!/bin/sh\nprintf invoked > \"{markerPath}\"\nexit {exitCode}\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    private static async Task<string> CreateOutputStubAsync(string projectDirectory)
    {
        var toolDirectory = Path.Join(projectDirectory, "tools");
        Directory.CreateDirectory(toolDirectory);
        var path = Path.Join(toolDirectory, "tailwindcss");
        await File.WriteAllTextAsync(path, "#!/bin/sh\nprintf 'generated css\\n'\nprintf '≈ tailwindcss v4.1.18\\nDone in 34ms\\nError: boom\\n' >&2\nexit 1\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    private static string GetTailwindProjectPath()
    {
        var repositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        return Path.Join(repositoryRoot, "Web", "ForgeTrust.AppSurface.Web.Tailwind", "ForgeTrust.AppSurface.Web.Tailwind.csproj");
    }

    private static void SkipWhenWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            throw Xunit.Sdk.SkipException.ForSkip("Unix executable stubs are not supported on Windows.");
        }
    }

    private static string GetTailwindTargetsPath()
    {
        var repositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        return Path.Join(repositoryRoot, "Web", "ForgeTrust.AppSurface.Web.Tailwind", "build", "ForgeTrust.AppSurface.Web.Tailwind.targets");
    }

    private static string GetReleaseManifestPath()
    {
        var repositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        return Path.Join(repositoryRoot, "Web", "ForgeTrust.AppSurface.Web.Tailwind", "tailwind.release.json");
    }
}
