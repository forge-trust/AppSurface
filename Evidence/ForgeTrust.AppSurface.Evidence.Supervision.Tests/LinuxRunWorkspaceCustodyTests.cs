using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Tests custody inventory decisions and the original account-close sequence.</summary>
public sealed class LinuxRunWorkspaceCustodyTests
{
    [Theory]
    [InlineData("evidence-plan.json", (int)LinuxCustodyNodeKind.Plan)]
    [InlineData("evidence-manifest.json", (int)LinuxCustodyNodeKind.Manifest)]
    [InlineData("evidence-summary.json", (int)LinuxCustodyNodeKind.Summary)]
    public void FixedEvidenceNamesMapToTheirClosedCustodyRoles(string name, int expectedKind) =>
        Assert.Equal((LinuxCustodyNodeKind)expectedKind, LinuxRunWorkspace.KindForEvidenceName(name));

    [Theory]
    [InlineData("canary")]
    [InlineData("Evidence-plan.json")]
    [InlineData("../evidence-plan.json")]
    [InlineData(null)]
    public void UnknownEvidenceNamesRejectWithoutEcho(string? name)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(() => LinuxRunWorkspace.KindForEvidenceName(name));

        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("canary", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CustodyInventoriesIgnoreEnumerationOrderButRequireExactNamesAndMultiplicity()
    {
        Assert.True(LinuxRunWorkspace.CustodyInventoriesMatch(
            ["raw-results", "worker", "output"], ["output", "raw-results", "worker"]));
        Assert.True(LinuxRunWorkspace.CustodyInventoriesMatch([], []));
        Assert.False(LinuxRunWorkspace.CustodyInventoriesMatch(["worker"], ["worker", "output"]));
        Assert.False(LinuxRunWorkspace.CustodyInventoriesMatch(["worker", "output"], ["worker"]));
        Assert.False(LinuxRunWorkspace.CustodyInventoriesMatch(
            ["worker", "output"], ["worker", "raw-results"]));
        Assert.False(LinuxRunWorkspace.CustodyInventoriesMatch(
            ["worker", "worker"], ["worker", "output"]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FinalCustodyCheckWaitsForTheOriginalAccountClose(bool closeFails, bool recheckFails)
    {
        var wait = TimeSpan.FromSeconds(5);
        var closeFailure = new IOException("original account close");
        var recheckFailure = new IOException("final custody check");
        var closeAccounts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observations = new List<string>();
        var failures = new List<Exception>();
        var checks = 0;
        var gate = new object();
        var parentQuarantined = false;
        var state = new LinuxWorkspaceLifetime(() =>
        {
            Assert.False(Monitor.IsEntered(gate));
            parentQuarantined = true;
        });
        var cleanup = LinuxRunWorkspace.RootCustody.CloseAndRecheckAccountsAsync(() =>
        {
            observations.Add(++checks == 1 ? "initial check" : "final check");
            if (checks == 2 && recheckFails) throw recheckFailure;
        }, () =>
        {
            observations.Add("account close");
            return closeAccounts.Task;
        }, failures.Add, gate, state);

        try
        {
            Assert.Equal(["initial check", "account close"], observations);
            Assert.Empty(failures);
            Assert.False(cleanup.IsCompleted);

            if (closeFails) closeAccounts.SetException(closeFailure);
            else closeAccounts.SetResult();

            if (closeFails || recheckFails)
                await Assert.ThrowsAsync<EvidenceAdmissionException>(() => cleanup.WaitAsync(wait));
            else await cleanup.WaitAsync(wait);
            Assert.Equal(closeFails || recheckFails, parentQuarantined);
            Assert.Equal(!parentQuarantined, state.Available);
        }
        finally
        {
            closeAccounts.TrySetResult();
            if (!cleanup.IsCompleted) await cleanup.WaitAsync(wait);
        }

        Assert.Equal(["initial check", "account close", "final check"], observations);
        Assert.Equal((closeFails, recheckFails), (failures.Contains(closeFailure), failures.Contains(recheckFailure)));
        Assert.Equal((closeFails ? 1 : 0) + (recheckFails ? 1 : 0), failures.Count);
        if (closeFails && recheckFails) Assert.Equal([closeFailure, recheckFailure], failures);
    }

    [Fact]
    public async Task FailedInitialCustodyCheckSkipsAccountCloseAndStillRunsTheFinalCheck()
    {
        var custodyFailure = new IOException("initial custody check");
        var checks = 0;
        var failures = new List<Exception>();

        var state = new LinuxWorkspaceLifetime();
        var close = LinuxRunWorkspace.RootCustody.CloseAndRecheckAccountsAsync(() =>
        {
            if (++checks == 1) throw custodyFailure;
        }, () => throw new InvalidOperationException("account close must be skipped"), failures.Add, new(), state);

        await Assert.ThrowsAsync<EvidenceAdmissionException>(() => close);
        Assert.False(state.Available);
        Assert.Equal(2, checks);
        Assert.Same(custodyFailure, Assert.Single(failures));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OriginalCloseJoinsWorkerBeforeWorkspaceAndPreservesFirstFailure(bool workerFails, bool workspaceFails)
    {
        var worker = new PendingDisposal();
        var closed = 0;
        var failures = new LinuxCustodyFailureLatch();
        var closing = LinuxRunWorkspace.RootCustody.CloseOriginalOwnersAsync(worker, () =>
        {
            closed++;
            if (workspaceFails) throw new UnauthorizedAccessException("workspace-canary");
        }, failures);

        Assert.False(closing.IsCompleted);
        Assert.Equal(0, closed);
        if (workerFails) worker.Completion.SetException(new IOException("worker-canary"));
        else worker.Completion.SetResult();

        if (workerFails || workspaceFails)
        {
            var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(() => closing.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("ASEVD402", error.Code);
            Assert.Null(error.InnerException);
            var failure = Assert.IsType<LinuxCustodyFailure>(failures.First);
            Assert.Equal(SupervisionCustodyFailure.LocalCloseFailed, failure.Procedure);
            Assert.Equal(LinuxCustodyOperation.OriginalOwnerClose, failure.Operation);
            Assert.Null(failure.NodeKind);
            Assert.Equal(workerFails ? EvidenceNativeObservationErrorKind.Io : EvidenceNativeObservationErrorKind.AccessDenied,
                failure.ErrorKind);
            Assert.DoesNotContain("canary", failure.ToJson());
        }
        else
        {
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(failures.First);
        }
        Assert.Equal(1, closed);
        Assert.Equal(1, worker.Attempts);
    }

    [Fact]
    public async Task OriginalCloseAttemptsWorkspaceAfterFatalWorkerClose()
    {
        var worker = new PendingDisposal();
        var fatal = new OutOfMemoryException();
        var closed = 0;
        var failures = new LinuxCustodyFailureLatch();
        var closing = LinuxRunWorkspace.RootCustody.CloseOriginalOwnersAsync(worker, () =>
        {
            closed++;
            throw new IOException("later close failure");
        }, failures);
        worker.Completion.SetException(fatal);
        var escaped = await Assert.ThrowsAsync<OutOfMemoryException>(() => closing.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(fatal, escaped);
        Assert.Equal(1, closed);
        Assert.Null(failures.First);
    }

    private sealed class PendingDisposal : IAsyncDisposable
    {
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Attempts { get; private set; }

        public ValueTask DisposeAsync()
        {
            Attempts++;
            return new ValueTask(Completion.Task);
        }
    }
}
