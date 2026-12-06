using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Tests the worker's closed natural-exit and joined-output success predicate as detached data.</summary>
public sealed class LinuxWorkerSuccessfulCompletionPredicateTests
{
    [Fact]
    public async Task OnlyZeroNaturalExitWithSuccessfulJoinedStreamsPasses()
    {
        using var stdout = new MemoryStream([1, 2, 3]);
        using var stderr = new MemoryStream([4, 5]);
        var output = await new SupervisionOutputCollector().CollectAsync(stdout, stderr, default);
        Assert.True(output.Successful);

        var terminal = Terminal(execMainCode: 1, execMainStatus: 0);
        Assert.True(LinuxWorkerProcess.HasSuccessfulTerminalAndOutput(terminal, output));
        Assert.False(LinuxWorkerProcess.HasSuccessfulTerminalAndOutput(null, output));
        Assert.False(LinuxWorkerProcess.HasSuccessfulTerminalAndOutput(
            terminal with { ExecMainCode = 0 }, output));
        Assert.False(LinuxWorkerProcess.HasSuccessfulTerminalAndOutput(
            terminal with { ExecMainCode = 2 }, output));
        Assert.False(LinuxWorkerProcess.HasSuccessfulTerminalAndOutput(
            terminal with { ExecMainStatus = 1 }, output));
        Assert.False(LinuxWorkerProcess.HasSuccessfulTerminalAndOutput(terminal, null));
    }

    [Fact]
    public async Task IncompleteCancelledOutputCannotTurnAZeroExitIntoSuccessfulCompletion()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var stdout = new MemoryStream([1]);
        using var stderr = new MemoryStream();
        var output = await new SupervisionOutputCollector().CollectAsync(stdout, stderr, cancellation.Token);

        Assert.False(output.Successful);
        Assert.Equal(SupervisionOutputFailure.Cancelled, output.Failure);
        Assert.False(output.Stdout.EndOfStream);
        Assert.False(output.Stderr.EndOfStream);
        Assert.False(LinuxWorkerProcess.HasSuccessfulTerminalAndOutput(
            Terminal(execMainCode: 1, execMainStatus: 0), output));
    }

    private static LinuxUnitProperties Terminal(int execMainCode, int execMainStatus) => new(
        "appsurface-evidence-worker-00000000000000000000000000000001.service", "loaded", "inactive", "exited",
        "/system.slice/appsurface-evidence-worker-00000000000000000000000000000001.service",
        0, 42, execMainCode, execMainStatus, "65010", "65011", "exec", "control-group", true, 30_000_000, 5_000_000);
}
