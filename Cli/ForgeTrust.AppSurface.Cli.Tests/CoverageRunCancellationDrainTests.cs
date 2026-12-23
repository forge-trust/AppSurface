using System.Diagnostics;
using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageRunCancellationDrainTests
{
    [Fact]
    public async Task FatalAbortSettlesWithoutJoiningBlockedCancellationCallbacks()
    {
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console, CancellationToken.None);
        var failure = new IOException("failed to start");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var registration = supervisor.CancellationToken.Register(() =>
        {
            entered.TrySetResult();
            release.Wait();
            throw new InvalidOperationException("secondary callback failure");
        });

        try
        {
            var abort = supervisor.AbortResourceRunAsync(failure);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await abort.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(failure, supervisor.ResourceFailure!.SourceException);
            Assert.True((await supervisor.TerminateAndDrainProcessesAsync()).Confirmed);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task CallerCancellationDrain_KillsAndRetainsLeaseUntilExit()
    {
        using var console = new FakeInMemoryConsole();
        using var caller = new CancellationTokenSource();
        await using var supervisor = CreateSupervisor(console, caller.Token);
        using var operation = supervisor.Start("project");
        var lease = operation.ReserveProcess();
        using var process = Process.Start(CreateLongRunningProcess())!;
        lease.Attach(process);

        caller.Cancel();
        var result = await supervisor.TerminateAndDrainProcessesAsync();

        Assert.True(result.Confirmed);
        Assert.Equal("complete", result.Status);
        Assert.True(process.HasExited);
        Assert.Equal(0, supervisor.RegisteredProcessLeaseCount);
    }

    [Fact]
    public async Task CancellationBeforeAttach_KillsLateProcessAndConfirmsDrain()
    {
        using var console = new FakeInMemoryConsole();
        using var caller = new CancellationTokenSource();
        await using var supervisor = CreateSupervisor(console, caller.Token);
        using var operation = supervisor.Start("project");
        var lease = operation.ReserveProcess();
        caller.Cancel();
        var drain = supervisor.TerminateAndDrainProcessesAsync();
        await Task.Yield();
        using var process = Process.Start(CreateLongRunningProcess())!;
        lease.Attach(process);

        var result = await drain;
        lease.Complete();

        Assert.True(result.Confirmed);
        Assert.True(process.HasExited);
        Assert.Equal(0, supervisor.RegisteredProcessLeaseCount);
    }

    [Fact]
    public async Task AlreadyExitedProcess_ConfirmsDrainWithoutChangingPrimaryCancellation()
    {
        using var console = new FakeInMemoryConsole();
        using var caller = new CancellationTokenSource();
        await using var supervisor = CreateSupervisor(console, caller.Token);
        using var operation = supervisor.Start("project");
        var lease = operation.ReserveProcess();
        using var process = Process.Start(CreateCompletedProcess())!;
        await process.WaitForExitAsync();
        lease.Attach(process);
        caller.Cancel();

        var result = await supervisor.TerminateAndDrainProcessesAsync();

        Assert.True(result.Confirmed);
        Assert.True(caller.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedCliWrapProcess_ReleasesLeaseAfterProcessDisposal(bool streamOutput)
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console, CancellationToken.None);
        using var operation = supervisor.Start("project");
        var request = new CoverageRunProcessRequest(
            "dotnet",
            ["--version"],
            directory.Path,
            streamOutput ? TestPathUtils.PathUnder(directory.Path, "dotnet-version.log") : null,
            null,
            operation.ReserveProcess());

        var result = await new CliWrapCoverageRunProcessRunner().RunAsync(request, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, supervisor.RegisteredProcessLeaseCount);
    }

    [Fact]
    public async Task CleanupTimeout_ReturnsUnconfirmedAndLeavesLeaseRegistered()
    {
        using var console = new FakeInMemoryConsole();
        using var caller = new CancellationTokenSource();
        await using var supervisor = CreateSupervisor(console, caller.Token, TimeSpan.FromMilliseconds(40), _ => { });
        var dispatcher = CoverageProcessTestSetup.CreateDispatcher(supervisor);
        var firstJob = new CoverageResourceJob(0, 0, 1, Shared: true, ["database"]);
        var secondJob = new CoverageResourceJob(1, 0, 1, Shared: true, ["database"]);
        var grants = dispatcher.Enqueue([
            firstJob,
            secondJob,
        ]);
        using var grant = await grants[0].WaitAsync(TimeSpan.FromSeconds(5));
        using var operation = supervisor.Start("project");
        var lease = operation.ReserveProcess();
        using var process = grant.Start(() => Process.Start(CreateLongRunningProcess()))!;
        lease.Attach(process);

        var result = await supervisor.TerminateAndDrainProcessesAsync();
        lease.Complete();

        Assert.False(result.Confirmed);
        Assert.Equal("deadline-exceeded", result.Status);
        Assert.Equal(1, supervisor.RegisteredProcessLeaseCount);
        Assert.True(grants[1].IsCanceled);
        Assert.False(process.HasExited);
        Assert.Null(dispatcher.Snapshot(firstJob)!.FinishMs);

        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
        await WaitForLeaseReleaseAsync(supervisor);
        Assert.Equal(0, supervisor.RegisteredProcessLeaseCount);
        grant.Dispose();
        Assert.NotNull(dispatcher.Snapshot(firstJob)!.FinishMs);
    }

    [Fact]
    public async Task SupervisorKeepsOneDispatcherAndSharesItsStartLock()
    {
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console, CancellationToken.None);
        var dispatcher = CoverageProcessTestSetup.CreateDispatcher(supervisor);
        Assert.Throws<InvalidOperationException>(() => CoverageProcessTestSetup.CreateDispatcher(supervisor));

        var job = new CoverageResourceJob(0, 0, 1, Shared: true, ["database"]);
        using var grant = await dispatcher.Enqueue([job])[0].WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(grant.Start(() => supervisor.IsAdmissionLockHeld));
        Assert.False(supervisor.IsAdmissionLockHeld);
    }

    [Fact]
    public async Task TerminalDrainRevokesUnstartedGrantBeforeAllowingItsStartCallback()
    {
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console, CancellationToken.None);
        var dispatcher = CoverageProcessTestSetup.CreateDispatcher(supervisor);
        var grants = dispatcher.Enqueue([
            new CoverageResourceJob(0, 0, 1, Shared: true, ["database"]),
            new CoverageResourceJob(1, 0, 1, Shared: true, ["database"]),
        ]);
        using var grant = await grants[0].WaitAsync(TimeSpan.FromSeconds(5));
        var starts = 0;

        var drain = await supervisor.TerminateAndDrainProcessesAsync();

        Assert.True(drain.Confirmed);
        Assert.Equal("complete", drain.Status);
        Assert.ThrowsAny<OperationCanceledException>(() => grant.Start(() => Interlocked.Increment(ref starts)));
        Assert.Equal(0, Volatile.Read(ref starts));
        Assert.True(grants[1].IsCanceled);
        Assert.ThrowsAny<OperationCanceledException>(() => CoverageProcessTestSetup.CreateDispatcher(supervisor));
    }

    [Fact]
    public async Task WatchdogClosesAdmissionBeforeItsCancellationCallbacksRun()
    {
        using var console = new FakeInMemoryConsole();
        await using var supervisor = new CoverageRunWatchdogSupervisor(
            CoverageRunWatchdogMode.Fail,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(20),
            CoverageTextWriters.Create(console.Output, console.Error),
            TimeProvider.System,
            CancellationToken.None);
        var dispatcher = CoverageProcessTestSetup.CreateDispatcher(supervisor);
        var grants = dispatcher.Enqueue([
            new CoverageResourceJob(0, 0, 1, Shared: true, ["database"]),
            new CoverageResourceJob(1, 0, 1, Shared: true, ["database"]),
        ]);
        using var grant = await grants[0].WaitAsync(TimeSpan.FromSeconds(5));
        // Register last so cancellation alone cannot close the queue before this observation.
        var admissionClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationCallback = supervisor.CancellationToken.Register(() =>
            admissionClosed.TrySetResult(grants[1].IsCanceled));
        using var operation = supervisor.Start("watchdog terminal publication");

        Assert.True(await admissionClosed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.ThrowsAny<OperationCanceledException>(() => grant.Start(() => true));
        var failure = Assert.Throws<CoverageExecutionException>(supervisor.ThrowIfFailed);

        Assert.Contains("ASCOV121", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KillerFailure_ReturnsFailedButReleasesLeaseAfterConfirmedExit()
    {
        using var console = new FakeInMemoryConsole();
        using var caller = new CancellationTokenSource();
        await using var supervisor = CreateSupervisor(console, caller.Token, processKiller: _ => throw new IOException("test failure"));
        using var operation = supervisor.Start("project");
        var lease = operation.ReserveProcess();
        using var process = Process.Start(CreateLongRunningProcess())!;
        lease.Attach(process);

        var result = await supervisor.TerminateAndDrainProcessesAsync();
        lease.Complete();
        Assert.Equal(1, supervisor.RegisteredProcessLeaseCount);
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
        await WaitForLeaseReleaseAsync(supervisor);

        Assert.False(result.Confirmed);
        Assert.Equal("failed", result.Status);
        Assert.Equal(0, supervisor.RegisteredProcessLeaseCount);
    }

    [Fact]
    public async Task ConcurrentDrainCallersShareOneCleanupAndPreserveCancellation()
    {
        using var console = new FakeInMemoryConsole();
        using var caller = new CancellationTokenSource();
        var kills = 0;
        await using var supervisor = CreateSupervisor(console, caller.Token, processKiller: process =>
        {
            Interlocked.Increment(ref kills);
            process.Kill(entireProcessTree: true);
        });
        using var operation = supervisor.Start("project");
        var lease = operation.ReserveProcess();
        using var process = Process.Start(CreateLongRunningProcess())!;
        lease.Attach(process);
        caller.Cancel();

        var first = supervisor.TerminateAndDrainProcessesAsync();
        var second = supervisor.TerminateAndDrainProcessesAsync();
        var results = await Task.WhenAll(first, second);

        Assert.Same(first, second);
        Assert.All(results, result => Assert.True(result.Confirmed));
        Assert.Equal(1, Volatile.Read(ref kills));
        Assert.True(caller.IsCancellationRequested);
    }

    [Fact]
    public async Task CancellationAndDrainPreventNewProcessLeases()
    {
        using var console = new FakeInMemoryConsole();
        using var caller = new CancellationTokenSource();
        await using var supervisor = CreateSupervisor(console, caller.Token);
        using var operation = supervisor.Start("project");

        caller.Cancel();
        var drain = await supervisor.TerminateAndDrainProcessesAsync();

        Assert.True(drain.Confirmed);
        Assert.ThrowsAny<OperationCanceledException>(() => operation.ReserveProcess());
        Assert.ThrowsAny<OperationCanceledException>(() => supervisor.Start("project"));
        Assert.Equal(0, supervisor.RegisteredProcessLeaseCount);
    }

    [Fact]
    public async Task UnobservableProcessCannotReturnAConfirmedDrain()
    {
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console, CancellationToken.None, processKiller: _ => { });
        using var operation = supervisor.Start("project");
        var lease = operation.ReserveProcess();
        using var process = new Process();
        process.Dispose();
        lease.Attach(process);
        lease.Complete();

        var drain = await supervisor.TerminateAndDrainProcessesAsync();
        Assert.False(drain.Confirmed);
        Assert.Equal(1, supervisor.RegisteredProcessLeaseCount);
        lease.Complete(processExited: true);
        Assert.Equal(0, supervisor.RegisteredProcessLeaseCount);
    }

    [Fact]
    public async Task ReservedNonResourceCommandCannotStartAfterDrainBegins()
    {
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console, CancellationToken.None);
        using var operation = supervisor.Start("build");
        var lease = operation.ReserveProcess();
        var drain = supervisor.TerminateAndDrainProcessesAsync();
        var request = new CoverageRunProcessRequest(
            "dotnet", ["--version"], Environment.CurrentDirectory, null, null, lease);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CliWrapCoverageRunProcessRunner().RunAsync(request, CancellationToken.None));

        Assert.True((await drain).Confirmed);
        Assert.Equal(0, supervisor.RegisteredProcessLeaseCount);
    }

    [Fact]
    public async Task ExplicitDrainPreventsLateProcessLeaseEvenWithoutCancellation()
    {
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console, CancellationToken.None);
        using var operation = supervisor.Start("project");

        var drain = await supervisor.TerminateAndDrainProcessesAsync();

        Assert.True(drain.Confirmed);
        Assert.ThrowsAny<OperationCanceledException>(() => operation.ReserveProcess());
        Assert.ThrowsAny<OperationCanceledException>(() => supervisor.Start("project"));
        Assert.Equal(0, supervisor.RegisteredProcessLeaseCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DrainJoinersSeeTheSameCleanupFailure(bool cancelled)
    {
        using var console = new FakeInMemoryConsole();
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var attempts = 0;
        var failed = new IOException("cleanup failed");
        await using var supervisor = new CoverageRunWatchdogSupervisor(
            CoverageRunWatchdogMode.Off, TimeSpan.Zero, TimeSpan.FromMinutes(1),
            CoverageTextWriters.Create(console.Output, console.Error), TimeProvider.System, CancellationToken.None,
            processCleanupStarted: () =>
            {
                Interlocked.Increment(ref attempts);
                if (cancelled) throw new OperationCanceledException(caller.Token);
                throw failed;
            });

        var first = supervisor.TerminateAndDrainProcessesAsync();
        var second = supervisor.TerminateAndDrainProcessesAsync();
        Assert.Same(first, second);
        Assert.Equal(1, attempts);
        if (cancelled)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            Assert.Equal(caller.Token, error.CancellationToken);
        }
        else
        {
            Assert.Same(failed, await Assert.ThrowsAsync<IOException>(() => first));
        }
    }

    private static CoverageRunWatchdogSupervisor CreateSupervisor(
        FakeInMemoryConsole console,
        CancellationToken cancellationToken,
        TimeSpan? cleanupTimeout = null,
        Action<Process>? processKiller = null)
        => new(
            CoverageRunWatchdogMode.Off,
            TimeSpan.Zero,
            TimeSpan.FromMinutes(1),
            CoverageTextWriters.Create(console.Output, console.Error),
            TimeProvider.System,
            cancellationToken,
            processKiller: processKiller,
            processCleanupTimeout: cleanupTimeout);

    private static ProcessStartInfo CreateLongRunningProcess()
        => OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping.exe", "127.0.0.1 -n 30") { UseShellExecute = false, CreateNoWindow = true }
            : new ProcessStartInfo("/bin/sleep", "30") { UseShellExecute = false };

    private static ProcessStartInfo CreateCompletedProcess()
        => OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c exit 0") { UseShellExecute = false, CreateNoWindow = true }
            : new ProcessStartInfo("/bin/sh", "-c \"exit 0\"") { UseShellExecute = false };

    private static async Task WaitForLeaseReleaseAsync(CoverageRunWatchdogSupervisor supervisor)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (supervisor.RegisteredProcessLeaseCount != 0)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

}
