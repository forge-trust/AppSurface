using System.Text.Json;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Testing;
using ForgeTrust.RazorWire.Cli;
using Microsoft.Extensions.Logging;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class DocsProjectHostLauncherTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("appsurface-project-launcher-test-");
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(_ => { });

    private string ProjectPath => TestPathUtils.PathUnder(_root.FullName, "Pilot.csproj");

    [Theory]
    [InlineData(null)]
    [InlineData("http://127.0.0.1:51234")]
    public async Task StartAndReadHandoffAsync_UsesTheReceiptOriginRegardlessOfListenerLogs(string? loggedAddress)
    {
        await WriteProjectAsync();
        CapturingTargetAppProcessFactory? factory = null;
        var process = new CapturingTargetAppProcess(loggedAddress, onStart: () =>
        {
            var variables = Assert.IsType<ProcessLaunchSpec>(factory?.LastSpec).EnvironmentOverrides;
            var receipt = AppSurfaceDocsProjectHandoffDocument.CreatePreview(
                variables["AppSurfaceDocs__ProjectHandoff__RunId"], "architecture", "/guide") with
            {
                Origin = "http://[::1]:5017"
            };
            File.WriteAllText(variables["AppSurfaceDocs__ProjectHandoff__Path"], JsonSerializer.Serialize(receipt));
        });
        factory = new CapturingTargetAppProcessFactory(process);
        var launcher = CreateLauncher(new CapturingCommandExecutor(), factory);
        var request = CreateRequest(CreateHostArgs([], TimeSpan.FromSeconds(10)), "Production", "preview");

        await using var session = await launcher.StartAndReadHandoffAsync(request, CancellationToken.None);

        Assert.Equal("http://[::1]:5017", session.Handoff.BaseUrl);
        Assert.Equal("/guide", session.Handoff.DocsRootPath);
        Assert.False(session.Process.HasExited);
    }

    [Fact]
    public async Task StartAsync_UsesAnIsolatedPublishAndPrivateHandoffForTheSelectedProject()
    {
        await WriteProjectAsync();
        var executor = new CapturingCommandExecutor();
        var process = new CapturingTargetAppProcess("http://127.0.0.1:51234");
        var processFactory = new CapturingTargetAppProcessFactory(process);
        var launcher = CreateLauncher(executor, processFactory);

        var child = await launcher.StartAsync(
            CreateRequest(CreateHostArgs(
                [
                    "--environment", "Development",
                    "--keep", "value"
                ],
                TimeSpan.FromSeconds(5)) with
            {
                StrictHarvest = true
            }, "Staging", "export"),
            CancellationToken.None);

        var publish = Assert.Single(executor.Invocations, invocation => invocation.Arguments[0] == "publish");
        var publishOutput = GetArgument(publish.Arguments, "-o");
        var runDirectory = Directory.GetParent(publishOutput)!.FullName;
        var artifactsPath = GetArgument(publish.Arguments, "--artifacts-path");
        var processSpec = Assert.IsType<ProcessLaunchSpec>(processFactory.LastSpec);
        var handoffPath = TestPathUtils.PathUnder(runDirectory, "handoff.json");

        Assert.Equal(TestPathUtils.PathUnder(runDirectory, "artifacts"), artifactsPath);
        Assert.Equal("net10.0", GetArgument(publish.Arguments, "-f"));
        Assert.False(child.HasExited);
        Assert.Equal(handoffPath, child.HandoffPath);
        Assert.Equal(32, child.RunId.Length);
        Assert.True(Directory.Exists(runDirectory));
        Assert.False(File.Exists(handoffPath));
        Assert.Contains("Pilot.dll", processSpec.Arguments[0], StringComparison.Ordinal);
        Assert.Contains("--keep", processSpec.Arguments);
        Assert.Contains("value", processSpec.Arguments);
        Assert.DoesNotContain("--environment", processSpec.Arguments);
        Assert.DoesNotContain("Development", processSpec.Arguments);
        Assert.DoesNotContain("--AppSurfaceDocs:Harvest:FailOnFailure", processSpec.Arguments);
        Assert.Equal("Staging", processSpec.EnvironmentOverrides["ASPNETCORE_ENVIRONMENT"]);
        Assert.Equal("Staging", processSpec.EnvironmentOverrides["DOTNET_ENVIRONMENT"]);
        Assert.Equal("export", processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__Mode"]);
        Assert.Equal(handoffPath, processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__Path"]);
        Assert.Equal(child.RunId, processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__RunId"]);
        Assert.Equal("architecture", processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__Instance"]);
        Assert.Equal("True", processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__Strict"]);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(runDirectory));
        }

        await child.DisposeAsync();

        Assert.True(process.Disposed);
        Assert.False(Directory.Exists(runDirectory));
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(true, "DEFAULT", true)]
    [InlineData(true, "architecture", false)]
    public async Task StartAsync_ForwardsStrictPreviewToTheSelectedInstance(
        bool strictHarvest,
        string? instanceName,
        bool forwardLegacyOption)
    {
        await WriteProjectAsync();
        var executor = new CapturingCommandExecutor();
        var process = new CapturingTargetAppProcess("http://localhost:51235");
        var processFactory = new CapturingTargetAppProcessFactory(process);
        var launcher = CreateLauncher(executor, processFactory);

        var hostArgs = CreateHostArgs([], TimeSpan.FromSeconds(5)) with
        {
            StrictHarvest = strictHarvest,
            ProjectLaunch = new AppSurfaceDocsProjectLaunch(ProjectPath, "net10.0", instanceName)
        };
        var child = await launcher.StartAsync(
            CreateRequest(hostArgs, "Development", "preview"),
            CancellationToken.None);

        var processSpec = Assert.IsType<ProcessLaunchSpec>(processFactory.LastSpec);
        var publish = Assert.Single(executor.Invocations, invocation => invocation.Arguments[0] == "publish");
        var runDirectory = Directory.GetParent(GetArgument(publish.Arguments, "-o"))!.FullName;

        const string strictOption = "--AppSurfaceDocs:Harvest:FailOnFailure";
        Assert.Equal(forwardLegacyOption, processSpec.Arguments.Contains(strictOption));
        if (forwardLegacyOption)
        {
            Assert.Equal("true", GetArgument(processSpec.Arguments, strictOption));
        }

        Assert.Equal(instanceName ?? "default", processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__Instance"]);
        Assert.Equal("preview", processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__Mode"]);
        Assert.Equal(strictHarvest.ToString(), processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__Strict"]);

        await child.DisposeAsync();

        Assert.False(Directory.Exists(runDirectory));
    }

    [Fact]
    public async Task StartAsync_WithoutStartupTimeout_StillUsesTheRequiredPrivateHandoff()
    {
        await WriteProjectAsync();
        var executor = new CapturingCommandExecutor();
        var process = new CapturingTargetAppProcess("http://127.0.0.1:51237");
        var processFactory = new CapturingTargetAppProcessFactory(process);
        var launcher = CreateLauncher(executor, processFactory);

        var child = await launcher.StartAsync(
            CreateRequest(CreateHostArgs(["--keep", "value"], timeout: null), "Production", "export"),
            CancellationToken.None);

        var processSpec = Assert.IsType<ProcessLaunchSpec>(processFactory.LastSpec);
        var publish = Assert.Single(executor.Invocations, invocation => invocation.Arguments[0] == "publish");
        var runDirectory = Directory.GetParent(GetArgument(publish.Arguments, "-o"))!.FullName;

        Assert.Equal("Production", processSpec.EnvironmentOverrides["ASPNETCORE_ENVIRONMENT"]);
        Assert.Equal("Production", processSpec.EnvironmentOverrides["DOTNET_ENVIRONMENT"]);
        Assert.Equal("export", processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__Mode"]);
        Assert.Equal("handoff.json", Path.GetFileName(processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__Path"]));
        Assert.Equal(32, processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__RunId"].Length);
        Assert.Equal("architecture", processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__Instance"]);
        Assert.Equal("False", processSpec.EnvironmentOverrides["AppSurfaceDocs__ProjectHandoff__Strict"]);
        Assert.Contains("Pilot.dll", processSpec.Arguments[0], StringComparison.Ordinal);
        Assert.Contains("--keep", processSpec.Arguments);
        Assert.Contains("value", processSpec.Arguments);
        Assert.Contains("--urls", processSpec.Arguments);
        Assert.Contains("http://127.0.0.1:0", processSpec.Arguments);

        await child.DisposeAsync();

        Assert.False(Directory.Exists(runDirectory));
    }

    [Fact]
    public async Task WaitForExitAsync_DelegatesToTheOwnedProcessAndReportsItsExitState()
    {
        await WriteProjectAsync();
        var executor = new CapturingCommandExecutor();
        var process = new CapturingTargetAppProcess("http://127.0.0.1:51238");
        var launcher = CreateLauncher(executor, new CapturingTargetAppProcessFactory(process));
        var child = await launcher.StartAsync(
            CreateRequest(CreateHostArgs([], TimeSpan.FromSeconds(5)), "Production", "preview"),
            CancellationToken.None);

        var exit = child.WaitForExitAsync(CancellationToken.None);

        Assert.False(child.HasExited);
        Assert.False(exit.IsCompleted);
        process.SignalExit();
        await exit;
        Assert.True(child.HasExited);

        await child.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_RemovesThePrivateRunEvenWhenTheChildFailsToStop()
    {
        await WriteProjectAsync();
        var executor = new CapturingCommandExecutor();
        var process = new CapturingTargetAppProcess(
            "http://127.0.0.1:51239",
            disposeException: new InvalidOperationException("stop failed"));
        var launcher = CreateLauncher(executor, new CapturingTargetAppProcessFactory(process));
        var child = await launcher.StartAsync(
            CreateRequest(CreateHostArgs([], TimeSpan.FromSeconds(5)), "Production", "preview"),
            CancellationToken.None);
        var publish = Assert.Single(executor.Invocations, invocation => invocation.Arguments[0] == "publish");
        var runDirectory = Directory.GetParent(GetArgument(publish.Arguments, "-o"))!.FullName;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => child.DisposeAsync().AsTask());

        Assert.Equal("stop failed", failure.Message);
        Assert.False(Directory.Exists(runDirectory));
    }

    [Fact]
    public void ProjectHostProcess_RejectsMissingOwnedState()
    {
        var runDirectory = TestPathUtils.PathUnder(_root.FullName, "run");
        var handoffPath = TestPathUtils.PathUnder(runDirectory, "handoff.json");
        var source = new CapturingTargetAppProcess();
        var logger = _loggerFactory.CreateLogger<AppSurfaceDocsProjectHostProcess>();

        Assert.Throws<ArgumentNullException>(() => new AppSurfaceDocsProjectHostProcess(
            null!, runDirectory, handoffPath, "run", logger));
        Assert.Throws<ArgumentNullException>(() => new AppSurfaceDocsProjectHostProcess(
            source, null!, handoffPath, "run", logger));
        Assert.Throws<ArgumentNullException>(() => new AppSurfaceDocsProjectHostProcess(
            source, runDirectory, null!, "run", logger));
        Assert.Throws<ArgumentNullException>(() => new AppSurfaceDocsProjectHostProcess(
            source, runDirectory, handoffPath, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new AppSurfaceDocsProjectHostProcess(
            source, runDirectory, handoffPath, "run", null!));
    }

    [Fact]
    public async Task StartAndReadHandoffAsync_RejectsAnExitedHostEvenWhenReceiptExists()
    {
        var path = TestPathUtils.PathUnder(_root.FullName, "handoff.json");
        await WritePreviewReceiptAsync(path);
        var process = new FakeDocsProjectHostProcess(path) { HasExited = true };
        var launcher = new FakeHandoffLauncher(process);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.StartAndReadHandoffAsync(
                CreateRequest(CreateHostArgs([], null), "Production", "preview"),
                CancellationToken.None));

        Assert.Contains("exited", failure.Message, StringComparison.Ordinal);
        Assert.True(process.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartAndReadHandoffAsync_PreservesStartupFailureWhenCleanupFails(bool loggingFails)
    {
        var path = TestPathUtils.PathUnder(_root.FullName, "handoff.json");
        var cleanupFailure = new InvalidOperationException("stop failed");
        var process = new FakeDocsProjectHostProcess(path) { HasExited = true, DisposeException = cleanupFailure };
        var logger = new RecordingLogger { ThrowOnLog = loggingFails };
        var launcher = new FakeHandoffLauncher(process, logger: logger);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.StartAndReadHandoffAsync(
                CreateRequest(CreateHostArgs([], null), "Production", "preview"),
                CancellationToken.None));

        Assert.Contains("exited before it wrote", failure.Message, StringComparison.Ordinal);
        Assert.True(process.Disposed);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Same(cleanupFailure, warning.Exception);
        Assert.Contains("dispose", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAndReadHandoffAsync_PropagatesFatalDisposalFailure()
    {
        var fatal = new InvalidProgramException("fatal disposal failure");
        var process = new FakeDocsProjectHostProcess(TestPathUtils.PathUnder(_root.FullName, "handoff.json"))
        {
            HasExited = true,
            DisposeException = fatal
        };
        var launcher = new FakeHandoffLauncher(process);

        var failure = await Assert.ThrowsAsync<InvalidProgramException>(() =>
            launcher.StartAndReadHandoffAsync(
                CreateRequest(CreateHostArgs([], null), "Production", "preview"),
                CancellationToken.None));

        Assert.Same(fatal, failure);
    }

    [Fact]
    public void TryLogCleanupWarning_PropagatesFatalLoggingFailure()
    {
        var fatal = new InvalidProgramException("fatal logging failure");

        Assert.Same(fatal, Assert.Throws<InvalidProgramException>(() =>
            AppSurfaceDocsProjectHostLauncherExtensions.TryLogCleanupWarning(() => throw fatal)));
    }

    [Fact]
    public async Task StartAndReadHandoffAsync_PreservesCallerCancellationWhenCleanupFails()
    {
        var path = TestPathUtils.PathUnder(_root.FullName, "handoff.json");
        await WritePreviewReceiptAsync(path);
        using var cancellation = new CancellationTokenSource();
        var process = new FakeDocsProjectHostProcess(path)
        {
            OnReadRunId = cancellation.Cancel,
            DisposeException = new InvalidOperationException("stop failed")
        };
        var launcher = new FakeHandoffLauncher(process);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            launcher.StartAndReadHandoffAsync(
                CreateRequest(CreateHostArgs([], null), "Production", "preview"),
                cancellation.Token));

        Assert.True(cancellation.IsCancellationRequested);
        Assert.True(process.Disposed);
    }

    [Fact]
    public async Task StartAndReadHandoffAsync_PreservesStartupTimeoutWhenCleanupFails()
    {
        var path = TestPathUtils.PathUnder(_root.FullName, "handoff.json");
        var timeProvider = new DocsProjectHostTestTimeProvider();
        var process = new FakeDocsProjectHostProcess(path)
        {
            OnHasExitedRead = timeProvider.FireTimer,
            DisposeException = new InvalidOperationException("stop failed")
        };
        var launcher = new FakeHandoffLauncher(process) { StartupTimeProvider = timeProvider };

        var failure = await Assert.ThrowsAsync<TimeoutException>(() =>
            launcher.StartAndReadHandoffAsync(
                CreateRequest(CreateHostArgs([], TimeSpan.FromSeconds(5)), "Production", "preview"),
                CancellationToken.None));

        Assert.Contains("private Docs handoff", failure.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
        Assert.True(process.Disposed);
    }

    [Fact]
    public async Task StartAndReadHandoffAsync_ObservesCancellationDuringReceiptValidation()
    {
        var path = TestPathUtils.PathUnder(_root.FullName, "handoff.json");
        await WritePreviewReceiptAsync(path);
        using var cancellation = new CancellationTokenSource();
        var process = new FakeDocsProjectHostProcess(path) { OnReadRunId = cancellation.Cancel };
        var launcher = new FakeHandoffLauncher(process);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            launcher.StartAndReadHandoffAsync(
                CreateRequest(CreateHostArgs([], null), "Production", "preview"),
                cancellation.Token));

        Assert.True(process.Disposed);
    }

    [Fact]
    public async Task StartAndReadHandoffAsync_StartupDeadlineExpiresWhileWaitingForReceipt()
    {
        var path = TestPathUtils.PathUnder(_root.FullName, "handoff.json");
        var timeProvider = new DocsProjectHostTestTimeProvider();
        var receiptWaitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new FakeDocsProjectHostProcess(path)
        {
            OnHasExitedRead = () => receiptWaitStarted.TrySetResult()
        };
        var launcher = new FakeHandoffLauncher(process) { StartupTimeProvider = timeProvider };

        var pending = launcher.StartAndReadHandoffAsync(
            CreateRequest(CreateHostArgs([], TimeSpan.FromSeconds(5)), "Production", "preview"),
            CancellationToken.None);
        await receiptWaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        timeProvider.FireTimer();

        var failure = await Assert.ThrowsAsync<TimeoutException>(() => pending);

        Assert.Contains("private Docs handoff", failure.Message, StringComparison.Ordinal);
        Assert.True(launcher.Started);
        Assert.True(process.Disposed);
    }

    [Fact]
    public async Task StartAndReadHandoffAsync_TimeoutDuringPublishRemovesThePrivateRunBeforeStartingTheChild()
    {
        await WriteProjectAsync();
        var timeProvider = new DocsProjectHostTestTimeProvider();
        var executor = new CapturingCommandExecutor(onPublish: timeProvider.FireTimer);
        var process = new CapturingTargetAppProcess();
        var processFactory = new CapturingTargetAppProcessFactory(process);
        var launcher = new ClockedLauncher(CreateLauncher(executor, processFactory), timeProvider);
        var args = CreateHostArgs([], TimeSpan.FromMilliseconds(100));

        var failure = await Assert.ThrowsAsync<TimeoutException>(() => launcher.StartAndReadHandoffAsync(
            CreateRequest(args, "Production", "export"),
            CancellationToken.None));

        var publish = Assert.Single(executor.Invocations, invocation => invocation.Arguments[0] == "publish");
        var runDirectory = Directory.GetParent(GetArgument(publish.Arguments, "-o"))!.FullName;
        Assert.Contains("0.1 seconds", failure.Message, StringComparison.Ordinal);
        Assert.False(process.Started);
        Assert.False(process.Disposed);
        Assert.False(Directory.Exists(runDirectory));
    }

    [Fact]
    public async Task StartAsync_WhenCallerCancelsDuringLaunch_CleansTheChildAndPrivateRun()
    {
        await WriteProjectAsync();
        using var cancellation = new CancellationTokenSource();
        var executor = new CapturingCommandExecutor();
        var process = new CapturingTargetAppProcess(onStart: cancellation.Cancel);
        var processFactory = new CapturingTargetAppProcessFactory(process);
        var launcher = CreateLauncher(executor, processFactory);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launcher.StartAsync(
            CreateRequest(CreateHostArgs([], TimeSpan.FromSeconds(5)), "Production", "export"),
            cancellation.Token));

        var publish = Assert.Single(executor.Invocations, invocation => invocation.Arguments[0] == "publish");
        var runDirectory = Directory.GetParent(GetArgument(publish.Arguments, "-o"))!.FullName;
        Assert.True(process.Disposed);
        Assert.False(Directory.Exists(runDirectory));
    }

    [Fact]
    public async Task StartAsync_WhenPublishFails_RemovesThePrivateRun()
    {
        await WriteProjectAsync();
        var executor = new CapturingCommandExecutor(publishExitCode: 17);
        var process = new CapturingTargetAppProcess("http://127.0.0.1:51236");
        var processFactory = new CapturingTargetAppProcessFactory(process);
        var launcher = CreateLauncher(executor, processFactory);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.StartAsync(
            CreateRequest(CreateHostArgs([], TimeSpan.FromSeconds(5)), "Production", "export"),
            CancellationToken.None));

        var publish = Assert.Single(executor.Invocations, invocation => invocation.Arguments[0] == "publish");
        var runDirectory = Directory.GetParent(GetArgument(publish.Arguments, "-o"))!.FullName;
        Assert.Contains("exit code 17", failure.Message, StringComparison.Ordinal);
        Assert.False(process.Started);
        Assert.False(Directory.Exists(runDirectory));
    }

    [Fact]
    public async Task StartAsync_RejectsMissingProjectLaunchAndBlankEnvironment()
    {
        var launcher = CreateLauncher(new CapturingCommandExecutor(), new CapturingTargetAppProcessFactory(new CapturingTargetAppProcess()));
        var noProject = new AppSurfaceDocsHostArgs(_root.FullName, [], TimeSpan.FromSeconds(1), "Production");

        await Assert.ThrowsAsync<ArgumentNullException>(() => launcher.StartAsync(
            CreateRequest(noProject, "Production", "preview"),
            CancellationToken.None));
        await WriteProjectAsync();
        var project = CreateHostArgs([], TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ArgumentException>(() => launcher.StartAsync(
            CreateRequest(project, " ", "preview"),
            CancellationToken.None));
    }

    [Fact]
    public async Task StartAsync_RejectsUnsupportedHandoffModeBeforeCreatingAProcess()
    {
        var executor = new CapturingCommandExecutor();
        var process = new CapturingTargetAppProcess("http://127.0.0.1:51241");
        var launcher = CreateLauncher(executor, new CapturingTargetAppProcessFactory(process));

        var failure = await Assert.ThrowsAsync<ArgumentException>(() => launcher.StartAsync(
            CreateRequest(CreateHostArgs([], TimeSpan.FromSeconds(1)), "Production", "start"),
            CancellationToken.None));

        Assert.Contains("preview", failure.Message, StringComparison.Ordinal);
        Assert.Contains("export", failure.Message, StringComparison.Ordinal);
        Assert.Empty(executor.Invocations);
        Assert.False(process.Started);
    }

    private AppSurfaceDocsProjectHostLauncher CreateLauncher(
        CapturingCommandExecutor executor,
        CapturingTargetAppProcessFactory processFactory)
    {
        var resolver = new ExportSourceResolver(
            _loggerFactory,
            processFactory,
            new ThrowingHttpClientFactory(),
            executor)
        {
            ListeningUrlTimeout = TimeSpan.FromSeconds(10)
        };
        return new AppSurfaceDocsProjectHostLauncher(resolver, _loggerFactory.CreateLogger<AppSurfaceDocsProjectHostLauncher>());
    }

    private AppSurfaceDocsHostArgs CreateHostArgs(IReadOnlyList<string> forwardedArgs, TimeSpan? timeout) =>
        new(_root.FullName, forwardedArgs.ToArray(), timeout, "Production")
        {
            ProjectLaunch = new AppSurfaceDocsProjectLaunch(ProjectPath, "net10.0", "architecture")
        };

    private static AppSurfaceDocsProjectHandoffRequest CreateRequest(
        AppSurfaceDocsHostArgs hostArgs,
        string environmentName,
        string handoffMode) =>
        new(hostArgs, environmentName, handoffMode);

    private static Task WritePreviewReceiptAsync(string path)
    {
        var receipt = AppSurfaceDocsProjectHandoffDocument.CreatePreview("run", "architecture", "/docs");
        return File.WriteAllBytesAsync(path, receipt.SerializeForOrigin("http://127.0.0.1:51240"));
    }

    private async Task WriteProjectAsync()
    {
        await File.WriteAllTextAsync(
            ProjectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><AssemblyName>Pilot</AssemblyName></PropertyGroup></Project>");
    }

    private static string GetArgument(IReadOnlyList<string> arguments, string name)
    {
        for (var index = 0; index + 1 < arguments.Count; index++)
        {
            if (string.Equals(arguments[index], name, StringComparison.Ordinal))
            {
                return arguments[index + 1];
            }
        }

        throw new Xunit.Sdk.XunitException($"Expected argument '{name}' with a value.");
    }

    public void Dispose()
    {
        _loggerFactory.Dispose();
        _root.Delete(recursive: true);
    }

    private sealed class FakeHandoffLauncher(
        FakeDocsProjectHostProcess process,
        ILogger? logger = null) : IAppSurfaceDocsProjectHostLauncher
    {
        public bool Started { get; private set; }
        public ILogger? Logger => logger;
        public TimeProvider StartupTimeProvider { get; init; } = TimeProvider.System;

        public Task<IAppSurfaceDocsProjectHostProcess> StartAsync(
            AppSurfaceDocsProjectHandoffRequest request,
            CancellationToken cancellationToken)
        {
            Started = true;
            return Task.FromResult<IAppSurfaceDocsProjectHostProcess>(process);
        }
    }

    private sealed class ClockedLauncher(IAppSurfaceDocsProjectHostLauncher inner, TimeProvider timeProvider)
        : IAppSurfaceDocsProjectHostLauncher
    {
        public ILogger? Logger => inner.Logger;
        public TimeProvider StartupTimeProvider => timeProvider;

        public Task<IAppSurfaceDocsProjectHostProcess> StartAsync(
            AppSurfaceDocsProjectHandoffRequest request,
            CancellationToken cancellationToken) => inner.StartAsync(request, cancellationToken);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];
        public bool ThrowOnLog { get; init; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, exception, formatter(state, exception)));
            if (ThrowOnLog)
            {
                throw new InvalidOperationException("logging failed");
            }
        }
    }

    private sealed record CommandInvocation(
        string FileName,
        IReadOnlyList<string> Arguments,
        string WorkingDirectory);

    private sealed class CapturingCommandExecutor(int publishExitCode = 0, Action? onPublish = null) : ICommandExecutor
    {
        public List<CommandInvocation> Invocations { get; } = [];

        public async Task<ProcessResult> ExecuteCommandAsync(
            string fileName,
            IReadOnlyList<string> args,
            string workingDirectory,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations.Add(new CommandInvocation(fileName, args.ToArray(), workingDirectory));
            if (args[0] == "msbuild")
            {
                return new ProcessResult(0, "Pilot", string.Empty);
            }

            if (args[0] == "publish")
            {
                onPublish?.Invoke();
                var outputDirectory = GetArgument(args, "-o");
                if (publishExitCode == 0)
                {
                    var assemblyPath = TestPathUtils.PathUnder(outputDirectory, "Pilot.dll");
                    await File.WriteAllTextAsync(assemblyPath, string.Empty, cancellationToken);
                }

                return new ProcessResult(publishExitCode, string.Empty, string.Empty);
            }

            throw new InvalidOperationException($"Unexpected command '{string.Join(' ', args)}'.");
        }
    }

    private sealed class CapturingTargetAppProcessFactory(CapturingTargetAppProcess process) : ITargetAppProcessFactory
    {
        public ProcessLaunchSpec? LastSpec { get; private set; }

        public ITargetAppProcess Create(ProcessLaunchSpec spec)
        {
            LastSpec = spec;
            return process;
        }
    }

    private sealed class CapturingTargetAppProcess(
        string? listeningAddress = null,
        Action? onStart = null,
        Exception? disposeException = null) : ITargetAppProcess
    {
        public event Action<string>? OutputLineReceived;
        public event Action<string>? ErrorLineReceived
        {
            add { }
            remove { }
        }
        public event Action? Exited;

        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public bool HasExited { get; private set; }

        public void Start()
        {
            Started = true;
            onStart?.Invoke();
            if (listeningAddress is not null)
            {
                OutputLineReceived?.Invoke($"Now listening on: {listeningAddress}");
            }
        }

        public void SignalExit()
        {
            HasExited = true;
            Exited?.Invoke();
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            SignalExit();
            if (disposeException is not null)
            {
                throw disposeException;
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            throw new InvalidOperationException("The private handoff launcher must skip the generic HTTP probe.");
    }
}

internal sealed class DocsProjectHostTestTimeProvider : TimeProvider
{
    private ControlledTimer? _timer;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        _timer = new ControlledTimer(callback, state);
        return _timer;
    }

    public void FireTimer()
    {
        var timer = _timer ?? throw new Xunit.Sdk.XunitException("The startup deadline timer was not created.");
        timer.Fire();
    }

    private sealed class ControlledTimer(TimerCallback callback, object? state) : ITimer
    {
        private bool _disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;

        public void Dispose() => _disposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        public void Fire()
        {
            if (!_disposed)
            {
                callback(state);
            }
        }
    }
}
