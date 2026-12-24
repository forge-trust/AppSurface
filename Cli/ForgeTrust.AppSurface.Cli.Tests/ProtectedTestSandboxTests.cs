using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class ProtectedTestSandboxTests
{
    private const string Image = "mcr.microsoft.com/dotnet/sdk@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e";

    [Fact]
    public void FixedEnvironment_IsCompleteAndCannotBeChangedByCallers()
    {
        var environment = ProtectedTestSandbox.FixedEnvironment;
        Assert.Equal(environment.Length, environment.Select(value => value.Split('=', 2)[0]).Distinct().Count());
        Assert.Contains("HOME=/tmp", environment);
        Assert.Contains("TMPDIR=/tmp", environment);
        Assert.Contains("NUGET_PACKAGES=/packages", environment);
        Assert.Contains("DOTNET_CLI_HOME=/tmp", environment);
        Assert.DoesNotContain(environment, value => value.StartsWith("LD_", StringComparison.Ordinal)
            || value.StartsWith("DOTNET_ADDITIONAL_", StringComparison.Ordinal)
            || value.StartsWith("DOTNET_STARTUP_", StringComparison.Ordinal));
        environment[0] = "changed";
        Assert.DoesNotContain("changed", ProtectedTestSandbox.FixedEnvironment);
    }

    [Fact]
    public async Task Phases_RequireProbeAndUseOnlyTheirDesignatedWritableMounts()
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        var sandbox = fixture.Create(runner);
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("build", ".", [], fixture.Scratch, default));
        await sandbox.ProbeAsync(fixture.Scratch, default);
        Assert.Equal(6, runner.Creates.Count);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Scratch));

        foreach (var phase in new[] { "evaluate", "restore", "build", "discover", "run", "runtime" })
        {
            var result = await sandbox.RunAsync(phase, "nested/project", ["-c", "a b"], fixture.Scratch, default);
            Assert.Equal(0, result.ExitCode);
            var args = runner.Creates[^1];
            Assert.Contains("--read-only", args);
            Assert.Contains("none", args);
            Assert.Contains("no-new-privileges", args);
            Assert.Contains("HOME=/tmp", args);
            Assert.Contains("NUGET_PACKAGES=/packages", args);
            Assert.Equal("/src/nested/project", args[args.IndexOf("--workdir") + 1]);
            var mounts = ScriptedRunner.Mounts(args).ToDictionary(m => m.Target);
            Assert.Equal(phase == "restore", mounts["/packages"].Writable);
            Assert.Equal(phase == "build", mounts["/src/bin"].Writable);
            Assert.Equal(phase == "build", mounts["/src/nested/project/bin"].Writable);
            Assert.Equal(phase is "restore" or "build", mounts["/src/obj"].Writable);
            Assert.Equal(phase is "restore" or "build", mounts["/src/nested/project/obj"].Writable);
            Assert.False(mounts["/src"].Writable);
            Assert.False(mounts["/feed"].Writable);
            Assert.True(mounts["/tmp"].Writable);
            var separator = args.IndexOf("--");
            var environmentStart = args.IndexOf("-i") + 1;
            Assert.Equal(ProtectedTestSandbox.FixedEnvironment,
                args.Skip(environmentStart).Take(ProtectedTestSandbox.FixedEnvironment.Length));
            Assert.Equal(phase == "runtime" ? "/bin/sh" : "dotnet", args[separator + 1]);
            Assert.Equal(["-c", "a b"], args.Skip(separator + 2));
        }

        Assert.Empty(runner.Containers);
    }

    [Fact]
    public async Task InvalidInputs_FailBeforeDocker()
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        foreach (var projects in new string[][] { [], [".", "."], ["../escape"], ["/absolute"], ["a//b"], ["a/bin"], ["a/obj/b"], ["a\\b"] })
        {
            Assert.Throws<InvalidDataException>(() => fixture.Create(runner, projects));
        }

        Assert.Throws<InvalidDataException>(() => new ProtectedTestSandbox("sdk:latest", fixture.Source, fixture.Packages,
            fixture.Feed, ["."], runner, (501, 20)));
        Assert.Throws<InvalidDataException>(() => new ProtectedTestSandbox(Image, fixture.Source, fixture.Packages,
            fixture.Feed, ["."], runner, (0, 20)));
        Assert.Throws<InvalidDataException>(() => new ProtectedTestSandbox(Image, "relative", fixture.Packages,
            fixture.Feed, ["."], runner, (501, 20)));
        Assert.Throws<InvalidDataException>(() => new ProtectedTestSandbox(Image, fixture.Source, fixture.Source,
            fixture.Feed, ["."], runner, (501, 20)));
        var sandbox = fixture.Create(runner);
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.ProbeAsync(fixture.Source, default));
        File.WriteAllText(TestPathUtils.PathUnder(fixture.Scratch, "occupied"), "x");
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.ProbeAsync(fixture.Scratch, default));
        Assert.Empty(runner.Creates);
    }

    [Fact]
    public async Task InvalidPhaseDirectoryAndScratch_FailAfterProbe()
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        var sandbox = fixture.Create(runner);
        await sandbox.ProbeAsync(fixture.Scratch, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("other", ".", [], fixture.Scratch, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("run", "elsewhere", [], fixture.Scratch, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("run", "../escape", [], fixture.Scratch, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("run", ".", [], fixture.Source, default));
        File.WriteAllText(TestPathUtils.PathUnder(fixture.Scratch, "occupied"), "x");
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("run", ".", [], fixture.Scratch, default));
        Assert.Equal(6, runner.Creates.Count);
    }

    [Theory]
    [InlineData("daemon")]
    [InlineData("image")]
    [InlineData("create")]
    [InlineData("inspect")]
    [InlineData("malformed")]
    [InlineData("mount")]
    [InlineData("unsafe-host")]
    [InlineData("wrong-image")]
    [InlineData("missing-fields")]
    [InlineData("start")]
    [InlineData("guard")]
    [InlineData("incomplete")]
    [InlineData("write")]
    [InlineData("host-write")]
    [InlineData("teardown")]
    public async Task FailedProbe_InvalidatesProofAndRemovesContainers(string failure)
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner { Failure = failure };
        var sandbox = fixture.Create(runner);
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.ProbeAsync(fixture.Scratch, default));
        Assert.Contains("probe", exception.Message);
        Assert.DoesNotContain("worker-canary-958", exception.Message);
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("run", ".", [], fixture.Scratch, default));
        if (failure == "teardown")
        {
            Assert.True(sandbox.TeardownPending);
            Assert.Single(Directory.EnumerateDirectories(fixture.Scratch));
            Assert.Single(runner.Containers);
        }
        else
        {
            Assert.False(sandbox.TeardownPending);
            Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Scratch));
            Assert.Empty(runner.Containers);
        }
    }

    [Fact]
    public async Task ScratchCleanupKeepsPrimaryCancellationAndStillFailsClosedOnItsOwn()
    {
        using var fixture = new Fixture();
        var regularFile = TestPathUtils.PathUnder(fixture.Root, "not-a-directory");
        File.WriteAllText(regularFile, "");
        var original = new OperationCanceledException();
        await ProtectedTestSandbox.DeleteScratchAsync(regularFile, original);
        Assert.Equal("failed", original.Data["ProtectedTestScratchCleanup"]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ProtectedTestSandbox.DeleteScratchAsync(regularFile));
    }

    [Fact]
    public async Task Cancellation_RemovesAcceptedContainerAndInvalidatesProof()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var runner = new ScriptedRunner { CancelOnStart = cancellation };
        var sandbox = fixture.Create(runner);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sandbox.ProbeAsync(fixture.Scratch, cancellation.Token));
        Assert.Empty(runner.Containers);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Scratch));
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("run", ".", [], fixture.Scratch, default));
    }

    [Fact]
    public async Task MissingMountPoint_FailsBeforeCreatingContainer()
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        var sandbox = fixture.Create(runner);
        await sandbox.ProbeAsync(fixture.Scratch, default);
        Directory.Delete(TestPathUtils.PathUnder(fixture.Source, "bin"));
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("build", ".", [], fixture.Scratch, default));
        Assert.Equal(6, runner.Creates.Count);
    }

    [Fact]
    public async Task FailedSecondProbe_RevokesEarlierProof()
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        var sandbox = fixture.Create(runner);
        await sandbox.ProbeAsync(fixture.Scratch, default);
        runner.Failure = "image";
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.ProbeAsync(fixture.Scratch, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("build", ".", [], fixture.Scratch, default));
    }

    [Fact]
    public async Task NonzeroCommandExit_IsReturnedAfterTeardown()
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        var sandbox = fixture.Create(runner);
        await sandbox.ProbeAsync(fixture.Scratch, default);
        runner.Failure = "command";
        var result = await sandbox.RunAsync("run", ".", ["test"], fixture.Scratch, default);
        Assert.Equal(3, result.ExitCode);
        Assert.Empty(runner.Containers);
    }

    [Fact]
    public async Task Launch_PreservesArgumentsAndPlacesGuardBeforeTheCommand()
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        var sandbox = fixture.Create(runner);
        await sandbox.ProbeAsync(fixture.Scratch, default);
        string[] arguments = ["test", "--filter", "Name=one two;$(anything)", ""];
        await sandbox.RunAsync("run", "nested/project", arguments, fixture.Scratch, default);

        var create = runner.Creates[^1];
        Assert.Equal("never", create[create.IndexOf("--pull") + 1]);
        Assert.Equal("linux/arm64", create[create.IndexOf("--platform") + 1]);
        Assert.Equal("501:20", create[create.IndexOf("--user") + 1]);
        Assert.Equal("ALL", create[create.IndexOf("--cap-drop") + 1]);
        Assert.Equal("none", create[create.IndexOf("--ipc") + 1]);
        Assert.Equal("/usr/bin/env", create[create.IndexOf("--entrypoint") + 1]);
        var image = create.IndexOf(Image);
        Assert.Equal("-i", create[image + 1]);
        var guard = image + 2 + ProtectedTestSandbox.FixedEnvironment.Length;
        Assert.Equal("/bin/sh", create[guard]);
        Assert.Equal("-c", create[guard + 1]);
        Assert.Contains("/proc/self/mountinfo", create[guard + 2]);
        Assert.Equal(["guard", "501", "20"], create.Skip(guard + 3).Take(3));
        var separator = create.IndexOf("--");
        var mounts = ScriptedRunner.Mounts(create).ToArray();
        Assert.Equal(mounts.SelectMany(m => new[] { m.Target, m.Writable ? "rw" : "ro" }),
            create.Skip(guard + 6).Take(separator - guard - 6));
        Assert.Equal("dotnet", create[separator + 1]);
        Assert.Equal(arguments, create.Skip(separator + 2));
        Assert.Empty(runner.Containers);
    }

    [Theory]
    [InlineData("inspection-object")]
    [InlineData("inspection-empty")]
    [InlineData("wrong-user")]
    [InlineData("writable-root")]
    [InlineData("network")]
    [InlineData("ipc")]
    [InlineData("cap-add")]
    [InlineData("devices")]
    [InlineData("cap-drop")]
    [InlineData("security-opt")]
    [InlineData("extra-mount")]
    [InlineData("unknown-mount")]
    [InlineData("duplicate-mount")]
    [InlineData("mount-type")]
    [InlineData("mount-source")]
    [InlineData("propagation")]
    public async Task UnsafeInspection_RejectsLaunchAndRemovesContainer(string failure)
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        var sandbox = fixture.Create(runner);
        await sandbox.ProbeAsync(fixture.Scratch, default);
        runner.Failure = failure;
        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => sandbox.RunAsync("run", ".", ["test"], fixture.Scratch, default));
        Assert.Contains("mount-inspection", error.Message);
        Assert.Empty(runner.Containers);
    }

    [Theory]
    [InlineData("teardown")]
    [InlineData("teardown-list")]
    [InlineData("teardown-incomplete")]
    public async Task UnconfirmedRemoval_FailsThePhase(string failure)
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        var sandbox = fixture.Create(runner);
        await sandbox.ProbeAsync(fixture.Scratch, default);
        runner.Failure = failure;
        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => sandbox.RunAsync("build", ".", ["build"], fixture.Scratch, default));
        Assert.Contains("teardown", error.Message);
        Assert.DoesNotContain("worker-canary-958", error.Message);
        Assert.True(sandbox.TeardownPending);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => sandbox.RunAsync("build", ".", ["build"], fixture.Scratch, default));
    }

    [Fact]
    public async Task FailedRemovalCommand_AcceptsConfirmedAbsence()
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        var sandbox = fixture.Create(runner);
        await sandbox.ProbeAsync(fixture.Scratch, default);
        runner.Failure = "remove-result";
        Assert.Equal(0, (await sandbox.RunAsync("evaluate", ".", ["--version"], fixture.Scratch, default)).ExitCode);
        Assert.Empty(runner.Containers);
    }

    [Theory]
    [InlineData("daemon")]
    [InlineData("daemon-incomplete")]
    [InlineData("image")]
    [InlineData("image-platform")]
    [InlineData("image-id")]
    [InlineData("image-format")]
    [InlineData("create")]
    [InlineData("start")]
    [InlineData("guard")]
    [InlineData("incomplete")]
    public async Task Launch_RejectsUnverifiedInfrastructureAndCleansUp(string failure)
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        var sandbox = fixture.Create(runner);
        await sandbox.ProbeAsync(fixture.Scratch, default);
        runner.Failure = failure;
        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => sandbox.RunAsync("run", ".", ["test"], fixture.Scratch, default));
        Assert.DoesNotContain("worker-canary-958", error.Message);
        Assert.Empty(runner.Containers);
    }

    [Fact]
    public void Setup_RejectsUnsafeHostPathsAndOverlappingRoots()
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        foreach (var source in new[]
        {
            "", " ", "relative", Path.GetPathRoot(fixture.Root)!,
            TestPathUtils.PathUnder(fixture.Root, "comma,name"),
            TestPathUtils.PathUnder(fixture.Root, "quote\"name"),
            TestPathUtils.PathUnder(fixture.Root, "line\nname"),
            fixture.Source + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "source"
        })
        {
            Assert.Throws<InvalidDataException>(() => new ProtectedTestSandbox(Image, source, fixture.Packages,
                fixture.Feed, ["."], runner, (501, 20)));
        }

        foreach (var packages in new[]
        {
            fixture.Source.ToUpperInvariant(),
            TestPathUtils.PathUnder(fixture.Source, "packages"),
            fixture.Root
        })
        {
            Assert.Throws<InvalidDataException>(() => new ProtectedTestSandbox(Image, fixture.Source, packages,
                fixture.Feed, ["."], runner, (501, 20)));
        }

        Assert.Throws<InvalidDataException>(() => new ProtectedTestSandbox(Image, fixture.Source, fixture.Packages,
            fixture.Feed, [".", "PROJECT", "project"], runner, (501, 20)));
        Assert.Throws<InvalidDataException>(() => new ProtectedTestSandbox(Image, fixture.Source, fixture.Packages,
            fixture.Feed, ["."], runner, (0, 20)));
        Assert.Empty(runner.Creates);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("a/./b")]
    [InlineData("a/../b")]
    [InlineData("a,other")]
    [InlineData("a\"other")]
    [InlineData("a|other")]
    [InlineData("a\nother")]
    [InlineData("a/BIN")]
    public void Setup_RejectsUnsafeProjectDirectories(string project)
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        Assert.Throws<InvalidDataException>(() => fixture.Create(runner, [project]));
        Assert.Empty(runner.Creates);
    }

    [Fact]
    public async Task ScratchAndMountAncestors_MustBeSeparateAndUnlinked()
    {
        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        var sandbox = fixture.Create(runner);
        await sandbox.ProbeAsync(fixture.Scratch, default);
        var creates = runner.Creates.Count;
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("run", ".", [],
            TestPathUtils.PathUnder(fixture.Source, "obj"), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("run", ".", [], fixture.Root, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("run", ".", [],
            TestPathUtils.PathUnder(fixture.Root, "missing"), default));
        if (!OperatingSystem.IsWindows())
        {
            var link = TestPathUtils.PathUnder(fixture.Root, "linked");
            Directory.CreateSymbolicLink(link, fixture.Scratch);
            try
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("run", ".", [], link, default));
            }
            finally
            {
                Directory.Delete(link);
            }
        }

        Assert.Equal(creates, runner.Creates.Count);
    }

    [Fact]
    public async Task LinkedMountPoint_IsRejectedBeforeDocker()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new Fixture();
        var runner = new ScriptedRunner();
        var sandbox = fixture.Create(runner);
        await sandbox.ProbeAsync(fixture.Scratch, default);
        var bin = TestPathUtils.PathUnder(fixture.Source, "bin");
        Directory.Delete(bin);
        Directory.CreateSymbolicLink(bin, fixture.Packages);
        await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.RunAsync("build", ".", [], fixture.Scratch, default));
        Assert.Equal(6, runner.Creates.Count);
    }

    [LiveDockerFact]
    public async Task LiveDocker_ProvesBoundaryAndRunsPinnedSdk()
    {
        await using var fixture = new Fixture();
        var spaced = TestPathUtils.PathUnder(fixture.Source, "nested", "project name");
        Directory.CreateDirectory(TestPathUtils.PathUnder(spaced, "bin"));
        Directory.CreateDirectory(TestPathUtils.PathUnder(spaced, "obj"));
        var sandbox = new ProtectedTestSandbox(Image, fixture.Source, fixture.Packages, fixture.Feed,
            [".", "nested/project name"], new BoundedChildProcessRunner());
        await sandbox.ProbeAsync(fixture.Scratch, default);
        var result = await sandbox.RunAsync("evaluate", ".", ["--version"], fixture.Scratch, default);
        Assert.Equal(0, result.ExitCode);
        Assert.Matches(@"^\d+\.\d+\.\d+", result.StandardOutput);
        var runtimeScratch = TestPathUtils.PathUnder(fixture.Root, "runtime-scratch");
        Directory.CreateDirectory(runtimeScratch);
        var runtime = await sandbox.RunAsync("runtime", "nested/project name",
            ["-c", "printf '%s|%s|%s' \"$HOME\" \"$NUGET_PACKAGES\" \"$DOTNET_CLI_HOME\"; exit 7"], runtimeScratch, default);
        Assert.Equal(7, runtime.ExitCode);
        Assert.Equal("/tmp|/packages|/tmp", runtime.StandardOutput);
    }

    private sealed class LiveDockerFactAttribute : FactAttribute
    {
        public LiveDockerFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("APPSURFACE_TEST_PROTECTED_DOCKER") != "1")
            {
                Skip = "Set APPSURFACE_TEST_PROTECTED_DOCKER=1 to run the local pinned Docker probe.";
            }
        }
    }

    private sealed class Fixture : IDisposable, IAsyncDisposable
    {
        public Fixture()
        {
            var temp = OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath();
            Root = TestPathUtils.PathUnder(temp, "protected-sandbox-test-" + Guid.NewGuid().ToString("N"));
            Source = TestPathUtils.PathUnder(Root, "source");
            Packages = TestPathUtils.PathUnder(Root, "packages");
            Feed = TestPathUtils.PathUnder(Root, "feed");
            Scratch = TestPathUtils.PathUnder(Root, "scratch");
            foreach (var path in new[] { Packages, Feed, Scratch, TestPathUtils.PathUnder(Source, "bin"),
                         TestPathUtils.PathUnder(Source, "obj"), TestPathUtils.PathUnder(Source, "nested", "project", "bin"),
                         TestPathUtils.PathUnder(Source, "nested", "project", "obj") })
            {
                Directory.CreateDirectory(path);
            }
        }

        public string Root { get; }
        public string Source { get; }
        public string Packages { get; }
        public string Feed { get; }
        public string Scratch { get; }

        public ProtectedTestSandbox Create(ScriptedRunner runner, string[]? projects = null) =>
            new(Image, Source, Packages, Feed, projects ?? [".", "nested/project"], runner, (501, 20));

        public void Dispose() => Directory.Delete(Root, recursive: true);
        public ValueTask DisposeAsync() => new(ProtectedTestSandbox.DeleteScratchAsync(Root));
    }

    internal sealed class ScriptedRunner : IChildProcessRunner
    {
        private const string ImageId = "sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e";
        public string? Failure { get; set; }
        public CancellationTokenSource? CancelOnStart { get; init; }
        public List<List<string>> Creates { get; } = [];
        public Dictionary<string, List<string>> Containers { get; } = [];

        public Task<ChildProcessResult> RunAsync(ChildProcessRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("docker", request.FileName);
            var args = request.Arguments.ToList();
            ChildProcessResult result;
            switch (args[0])
            {
                case "info":
                    result = Failure == "daemon-incomplete" ? new(true, 0, "linux/arm64", "worker-canary-958", true)
                        : Failure == "daemon" ? Ok("linux/x86_64") : Ok("linux/aarch64");
                    break;
                case "image":
                    result = Failure switch
                    {
                        "image" => Error(),
                        "image-platform" => Ok("linux/amd64 " + ImageId),
                        "image-id" => Ok("linux/arm64 sha256:invalid"),
                        "image-format" => Ok("linux/arm64"),
                        _ => Ok("linux/arm64 " + ImageId)
                    };
                    break;
                case "create":
                    Creates.Add(args);
                    Containers.Add(args[args.IndexOf("--name") + 1], args);
                    result = Failure == "create" ? Error() : Ok("container");
                    break;
                case "inspect":
                    if (Failure == "inspect") { result = Error(); break; }
                    if (Failure == "malformed") { result = Ok("{"); break; }
                    if (Failure == "missing-fields") { result = Ok("[{}]"); break; }
                    if (Failure == "inspection-object") { result = Ok("{}"); break; }
                    if (Failure == "inspection-empty") { result = Ok("[]"); break; }
                    var declared = Mounts(Containers[args[^1]]).ToList();
                    var mounts = declared.Select((m, index) => new
                    {
                        Type = Failure == "mount-type" && index == 0 ? "volume" : "bind",
                        Source = Failure == "mount-source" && index == 0 ? "/unexpected" : m.Source,
                        Destination = Failure == "unknown-mount" && index == 0 ? "/unexpected"
                            : Failure == "duplicate-mount" && index == 1 ? declared[0].Target : m.Target,
                        RW = Failure == "mount" ? !m.Writable : m.Writable,
                        Propagation = "rprivate"
                    }).ToList();
                    if (Failure == "propagation" && mounts.Count > 0)
                    {
                        var first = mounts[0];
                        mounts[0] = new { first.Type, first.Source, first.Destination, first.RW, Propagation = "shared" };
                    }
                    if (Failure == "extra-mount") { mounts.Add(mounts[0]); }
                    result = Ok(JsonSerializer.Serialize(new[] { new
                    {
                        Image = Failure == "wrong-image" ? "other" : ImageId,
                        Config = new { User = Failure == "wrong-user" ? "0:0" : Containers[args[^1]][Containers[args[^1]].IndexOf("--user") + 1] },
                        Mounts = mounts,
                        HostConfig = new
                        {
                            ReadonlyRootfs = Failure != "writable-root", Privileged = Failure == "unsafe-host",
                            NetworkMode = Failure == "network" ? "host" : "none", IpcMode = Failure == "ipc" ? "host" : "none",
                            CapAdd = Failure == "cap-add" ? new[] { "SYS_ADMIN" } : null,
                            Devices = Failure == "devices" ? new[] { "device" } : Array.Empty<string>(),
                            CapDrop = Failure == "cap-drop" ? Array.Empty<string>() : new[] { "ALL" },
                            SecurityOpt = Failure == "security-opt" ? Array.Empty<string>() : new[] { "no-new-privileges" }
                        }
                    } }));
                    break;
                case "start":
                    if (CancelOnStart is not null)
                    {
                        CancelOnStart.Cancel();
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    if (Failure == "start") { result = new(false, -1, "", "worker-canary-958"); break; }
                    if (Failure == "guard") { result = new(true, 125, "", "worker-canary-958"); break; }
                    if (Failure == "command") { result = new(true, 3, "", ""); break; }
                    if (Failure == "incomplete") { result = new(true, 0, "", "worker-canary-958", true); break; }
                    var bound = Mounts(Containers[args[^1]]).ToDictionary(m => m.Target);
                    if (Containers[args[^1]].Contains("probe"))
                    {
                        var proofFiles = new Dictionary<string, string>
                        {
                            ["/src"] = "source-proof",
                            ["/packages"] = "proof",
                            ["/feed"] = "proof",
                            ["/src/bin"] = "proof",
                            ["/src/obj"] = "proof",
                            ["/src/nested/project/bin"] = "proof",
                            ["/src/nested/project/obj"] = "proof"
                        };
                        foreach (var (target, file) in proofFiles)
                        {
                            if (bound[target].Writable)
                            {
                                File.AppendAllText(TestPathUtils.PathUnder(bound[target].Source, file), "changed");
                            }
                        }
                        if (Failure == "host-write")
                        {
                            File.AppendAllText(TestPathUtils.PathUnder(bound["/src"].Source, "source-proof"), "unexpected");
                        }
                        if (Failure != "write")
                        {
                            File.WriteAllText(TestPathUtils.PathUnder(bound["/tmp"].Source, "proof"), "scratch");
                        }
                    }
                    result = Ok("");
                    break;
                case "rm":
                    if (Failure != "teardown") { Containers.Remove(args[^1]); }
                    result = Failure == "remove-result" ? Error() : Ok("");
                    break;
                case "container":
                    result = Failure == "teardown-list" ? Error()
                        : Failure == "teardown-incomplete" ? new(true, 0, "", "worker-canary-958", true)
                        : Ok(Containers.ContainsKey(args[4]["name=^/".Length..^1]) ? "container" : "");
                    break;
                default:
                    throw new InvalidOperationException("Unexpected Docker request.");
            }

            return Task.FromResult(result);
        }

        public static IEnumerable<(string Source, string Target, bool Writable)> Mounts(List<string> args)
        {
            for (var index = 0; index < args.Count; index++)
            {
                if (args[index] != "--mount") { continue; }
                var fields = args[++index].Split(',');
                yield return (fields[1]["source=".Length..], fields[2]["target=".Length..], fields.Length == 3);
            }
        }

        private static ChildProcessResult Ok(string output) => new(true, 0, output, "");
        private static ChildProcessResult Error() => new(true, 1, "", "worker-canary-958");
    }
}
