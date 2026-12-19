using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks procedure bookkeeping using actual coordinator operations.</summary>
public sealed class LinuxWorkerProcedureJoinTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("cancelled-start")]
    [InlineData("failed-stop")]
    public async Task OnlyJoinedProceduresWithTwoSuccessfulStopsPermitWorkerSettlement(string scenario)
    {
        var pending = new SupervisionPendingStart(LinuxUnitName.Create(LinuxUnitRole.Worker, Guid.NewGuid()));
        var start = pending.StartAsync(_ => Task.FromResult("/org/freedesktop/systemd1/job/42"),
            scenario == "cancelled-start" ? new CancellationToken(true) : default);
        if (scenario == "cancelled-start")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        else
            await start;

        var stops = 0;
        var attempts = 0;
        var stop = pending.StopAsync(_ =>
        {
            attempts++;
            if (scenario == "failed-stop" && attempts == 1) return Task.FromException(new IOException());
            stops++;
            return Task.CompletedTask;
        }, default);
        if (scenario == "success") await stop;
        else await Assert.ThrowsAsync<EvidenceAdmissionException>(() => stop);

        var snapshot = pending.Snapshot;
        Assert.True(snapshot.ReservedStartAndStopJoined);
        Assert.Equal(scenario != "failed-stop", LinuxWorkerProcess.HasJoinedWorkerProcedures(snapshot, stops, false));
        Assert.False(LinuxWorkerProcess.HasJoinedWorkerProcedures(snapshot, 1, false));
        Assert.False(LinuxWorkerProcess.HasJoinedWorkerProcedures(snapshot, 3, false));
        Assert.False(LinuxWorkerProcess.HasJoinedWorkerProcedures(snapshot, 2, true));
    }

    [Fact]
    public async Task FailureToLatchOutputStillClosesAndChecksWorkerResources()
    {
        var calls = new List<string>();
        var settled = await LinuxWorkerProcess.FinalizeWorkerResourcesAsync(
            dispatched: true,
            waitForStoppedUnitAndGroup: () => { calls.Add("group"); return Task.CompletedTask; },
            monitor: Task.CompletedTask,
            finalizeOutput: () => { calls.Add("output"); return Task.FromResult((Closed: true, Failed: true)); },
            latchExecutionFailure: () => { calls.Add("latch"); throw new IOException(); },
            disposeObservations: () => calls.Add("observations"),
            sampleFinalState: () => { calls.Add("sample"); return Task.FromResult((UnitJoined: true, GroupJoined: true)); },
            backend: null,
            checkAfterBackendClose: () => { calls.Add("check"); return true; });

        Assert.False(settled);
        Assert.Equal(["group", "output", "latch", "observations", "sample", "check"], calls);
    }

    [Fact]
    public async Task StoppingWithoutAReservedStartCannotAttestWorkerProcedures()
    {
        var pending = new SupervisionPendingStart(LinuxUnitName.Create(LinuxUnitRole.Worker, Guid.NewGuid()));
        var stops = 0;
        await pending.StopAsync(_ => { stops++; return Task.CompletedTask; }, default);

        Assert.Equal(1, stops);
        Assert.True(pending.Snapshot.IsSettled);
        Assert.False(LinuxWorkerProcess.HasJoinedWorkerProcedures(pending.Snapshot, 2, false));
    }
}
