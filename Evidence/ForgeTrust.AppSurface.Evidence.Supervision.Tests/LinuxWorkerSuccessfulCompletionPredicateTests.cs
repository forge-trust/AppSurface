using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Tests the worker's closed natural-exit and joined-output success predicate as detached data.</summary>
public sealed class LinuxWorkerSuccessfulCompletionPredicateTests
{
    [Theory]
    [InlineData("stop")]
    [InlineData("physical")]
    [InlineData("pending")]
    [InlineData("monitor")]
    [InlineData("output")]
    public async Task CustodyRejectsEachMissingPrerequisiteWithAllOthersSatisfied(string missing)
    {
        var lifetime = new SupervisionWorkerLifetime();
        var state = new LinuxWorkerSettlement(lifetime, () => Assert.Fail("Unexpected quarantine"));
        var pending = new SupervisionPendingStart(LinuxUnitName.Create(LinuxUnitRole.Worker, Guid.NewGuid()));
        await lifetime.StartAsync(_ => Task.CompletedTask, default);
        if (missing != "stop") await lifetime.StopAsync(() => Task.CompletedTask, () => Task.CompletedTask);
        if (missing != "pending") await pending.StopAsync(_ => Task.CompletedTask, default);
        var exit = new TaskCompletionSource<LinuxUnitProperties>(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = StartMonitor(state, exit.Task);
        if (missing != "monitor") await CompleteMonitorAsync();
        if (missing != "output") state.ObserveOutput(await SuccessfulOutput());
        if (missing != "physical") state.FinishJoins(true);

        var failure = Assert.Throws<EvidenceAdmissionException>(() => state.RequireCustodyJoins(pending.Snapshot));
        Assert.Equal("ASEVD410", failure.Code);

        if (missing == "monitor")
        {
            await CompleteMonitorAsync();
            state.RequireCustodyJoins(pending.Snapshot);
        }

        async Task CompleteMonitorAsync()
        {
            exit.SetResult(Terminal(1, 0));
            await monitor.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task ExitMonitorWaitsForDispatchAndChecksIdentityBeforePublishingTheOriginalSample()
    {
        var state = new LinuxWorkerSettlement(new SupervisionWorkerLifetime(), () => Assert.Fail("Unexpected quarantine"));
        var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource();
        var terminal = Terminal(1, 0);
        var calls = new List<string>();

        state.StartExitMonitor(dispatch.Task, token =>
        {
            Assert.Equal(deadline.Token, token);
            calls.Add("observe");
            return Task.FromResult(terminal);
        }, token =>
        {
            Assert.Equal(deadline.Token, token);
            Assert.Null(state.NaturalTerminal);
            calls.Add("identity");
        }, deadline.Token);

        Assert.Empty(calls);
        Assert.NotNull(state.Monitor);
        Assert.False(state.Monitor.IsCompleted);
        dispatch.SetResult();
        Assert.Same(terminal, await state.Monitor.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(["observe", "identity"], calls);
        Assert.Same(terminal, state.NaturalTerminal);
        Assert.False(state.PhysicallySettled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExitMonitorQuarantinesAndRejectsWithoutPublishingOnReadOrIdentityFailure(bool readFails)
    {
        var calls = new List<string>();
        var state = new LinuxWorkerSettlement(new SupervisionWorkerLifetime(), () => calls.Add("quarantine"));
        var fault = new IOException("private monitor failure");
        state.StartExitMonitor(Task.CompletedTask, _ =>
        {
            calls.Add("observe");
            return readFails ? Task.FromException<LinuxUnitProperties>(fault) : Task.FromResult(Terminal(1, 0));
        }, _ =>
        {
            calls.Add("identity");
            throw fault;
        }, default);

        Assert.NotNull(state.Monitor);
        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(() => state.Monitor);
        Assert.Equal("ASEVD410", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(fault.Message, error.Message);
        Assert.Equal(readFails ? ["observe", "quarantine"] : ["observe", "identity", "quarantine"], calls);
        Assert.Null(state.NaturalTerminal);
        Assert.False(state.PhysicallySettled);
        Assert.Throws<EvidenceAdmissionException>(state.RequireActive);
    }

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

    [Fact]
    public async Task CustodyWaitsForTheOriginalMonitorPendingStartAndOutputEvenAfterStop()
    {
        var lifetime = new SupervisionWorkerLifetime();
        var state = new LinuxWorkerSettlement(lifetime, () => Assert.Fail("Unexpected quarantine"));
        var pending = new SupervisionPendingStart(LinuxUnitName.Create(LinuxUnitRole.Worker, Guid.NewGuid()));
        void RejectCustody() => Assert.Throws<EvidenceAdmissionException>(() => state.RequireCustodyJoins(pending.Snapshot));
        state.RequireActive();
        RejectCustody();
        Assert.Throws<EvidenceAdmissionException>(() => { _ = state.RequireMonitor(); });
        Assert.Throws<EvidenceAdmissionException>(() => state.JoinedOutput);
        Assert.Throws<EvidenceAdmissionException>(state.RequireSuccessfulExit);

        await lifetime.StartAsync(_ => Task.CompletedTask, default);
        Assert.Throws<EvidenceAdmissionException>(() => { _ = state.RequireMonitor(); });
        await lifetime.StopAsync(() => Task.CompletedTask, () => Task.CompletedTask);
        Assert.Throws<EvidenceAdmissionException>(state.RequireActive);
        Assert.Throws<EvidenceAdmissionException>(() => state.JoinedOutput);
        Assert.Throws<EvidenceAdmissionException>(state.RequireSuccessfulExit);
        RejectCustody();

        state.FinishJoins(true);
        RejectCustody();
        await pending.StopAsync(_ => Task.CompletedTask, default);
        RejectCustody();
        var exit = new TaskCompletionSource<LinuxUnitProperties>(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = StartMonitor(state, exit.Task);
        Assert.Same(monitor, state.RequireMonitor());
        RejectCustody();
        var terminal = Terminal(1, 0);
        exit.SetResult(terminal);
        Assert.Same(terminal, await state.RequireMonitor().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Same(terminal, state.NaturalTerminal);
        RejectCustody();
        Assert.Throws<EvidenceAdmissionException>(state.RequireSuccessfulExit);

        using var stdout = new MemoryStream([1]);
        using var stderr = new MemoryStream();
        var output = await new SupervisionOutputCollector().CollectAsync(stdout, stderr, default);
        state.ObserveOutput(output);
        Assert.Same(output, state.JoinedOutput);
        state.RequireCustodyJoins(pending.Snapshot);
        state.RequireSuccessfulExit();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResourceFailureQuarantinesBeforeDisposalCompletionAndPreventsSuccess(bool duringJoin)
    {
        var lifetime = new SupervisionWorkerLifetime();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quarantined = false;
        var state = new LinuxWorkerSettlement(lifetime, () =>
        {
            Assert.False(completion.Task.IsCompleted);
            quarantined = true;
        });
        if (duringJoin)
        {
            Assert.Throws<EvidenceAdmissionException>(() => state.FinishJoins(false));
            Assert.Throws<EvidenceAdmissionException>(state.RequireActive);
            state.CompleteDisposal(true, completion);
            await completion.Task;
        }
        else
        {
            state.FinishJoins(true);
            state.CompleteDisposal(false, completion);
            await Assert.ThrowsAsync<EvidenceAdmissionException>(() => completion.Task);
        }
        Assert.True(quarantined);
        Assert.Equal(!duringJoin, state.PhysicallySettled);
        await lifetime.StopAsync(() => Task.CompletedTask, () => Task.CompletedTask);
        Assert.Throws<EvidenceAdmissionException>(state.RequireSuccessfulExit);
    }

    [Fact]
    public async Task FailedContainmentRejectsSuccessfulExecutionEvenWhenFinalizationJoins()
    {
        var lifetime = new SupervisionWorkerLifetime();
        var state = new LinuxWorkerSettlement(lifetime, () => { });
        await Assert.ThrowsAsync<EvidenceAdmissionException>(() => lifetime.StopAsync(
            () => throw new IOException(), () => { state.FinishJoins(true); return Task.CompletedTask; }));
        Assert.True(state.PhysicallySettled);
        Assert.Throws<EvidenceAdmissionException>(state.RequireSuccessfulExit);
    }

    [Fact]
    public async Task DisposalFailureRejectsOtherwiseSuccessfulEvidenceAfterPhysicalSettlement()
    {
        var lifetime = new SupervisionWorkerLifetime();
        var state = new LinuxWorkerSettlement(lifetime, () => { });
        await lifetime.StartAsync(_ => Task.CompletedTask, default);
        await lifetime.StopAsync(() => Task.CompletedTask, () => Task.CompletedTask);
        await StartMonitor(state, Task.FromResult(Terminal(1, 0)));
        state.ObserveOutput(await SuccessfulOutput());
        state.FinishJoins(true);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        state.CompleteDisposal(false, disposed);

        await Assert.ThrowsAsync<EvidenceAdmissionException>(() => disposed.Task);

        Assert.True(state.PhysicallySettled);
        Assert.False(lifetime.Failed);
        Assert.Throws<EvidenceAdmissionException>(state.RequireSuccessfulExit);
    }

    [Fact]
    public async Task ContainmentFailureRejectsOtherwiseSuccessfulEvidenceAfterPhysicalSettlement()
    {
        var lifetime = new SupervisionWorkerLifetime();
        var state = new LinuxWorkerSettlement(lifetime, () => { });
        await lifetime.StartAsync(_ => Task.CompletedTask, default);
        await Assert.ThrowsAsync<EvidenceAdmissionException>(() => lifetime.StopAsync(
            () => throw new IOException("containment failed"), () =>
            {
                state.FinishJoins(true);
                return Task.CompletedTask;
            }));
        await StartMonitor(state, Task.FromResult(Terminal(1, 0)));
        state.ObserveOutput(await SuccessfulOutput());

        Assert.True(state.PhysicallySettled);
        Assert.True(lifetime.Failed);
        Assert.Throws<EvidenceAdmissionException>(state.RequireSuccessfulExit);
    }

    [Fact]
    public async Task FailedOutputReceiptRemainsAvailableAfterPhysicalSettlementButBlocksSuccessAndCustody()
    {
        var lifetime = new SupervisionWorkerLifetime();
        var state = new LinuxWorkerSettlement(lifetime, () => { });
        var pending = new SupervisionPendingStart(LinuxUnitName.Create(LinuxUnitRole.Worker, Guid.NewGuid()));
        await lifetime.StartAsync(_ => Task.CompletedTask, default);
        await lifetime.StopAsync(() => Task.CompletedTask, () => Task.CompletedTask);
        await pending.StopAsync(_ => Task.CompletedTask, default);
        await StartMonitor(state, Task.FromResult(Terminal(1, 0)));
        using var stdout = new MemoryStream([1, 2]);
        using var stderr = new MemoryStream();
        var output = await new SupervisionOutputCollector(receivedByteLimit: 1, prefixByteLimit: 0)
            .CollectAsync(stdout, stderr, default);
        Assert.False(output.Successful);
        state.ObserveOutput(output);
        state.FinishJoins(true);

        Assert.Same(output, state.JoinedOutput);
        Assert.Throws<EvidenceAdmissionException>(() => state.RequireCustodyJoins(pending.Snapshot));
        Assert.Throws<EvidenceAdmissionException>(state.RequireSuccessfulExit);
    }

    private static Task<LinuxUnitProperties> StartMonitor(LinuxWorkerSettlement state, Task<LinuxUnitProperties> exit)
    {
        state.StartExitMonitor(Task.CompletedTask, _ => exit, _ => { }, default);
        Assert.NotNull(state.Monitor);
        return state.Monitor;
    }

    private static async Task<SupervisionOutputReceipt> SuccessfulOutput()
    {
        using var stdout = new MemoryStream([1]);
        using var stderr = new MemoryStream([2]);
        return await new SupervisionOutputCollector().CollectAsync(stdout, stderr, default);
    }

    private static LinuxUnitProperties Terminal(int execMainCode, int execMainStatus) => new(
        "appsurface-evidence-worker-00000000000000000000000000000001.service", "loaded", "inactive", "exited",
        "/system.slice/appsurface-evidence-worker-00000000000000000000000000000001.service",
        0, 42, execMainCode, execMainStatus, "65010", "65011", "exec", "control-group", true, 30_000_000, 5_000_000);
}
