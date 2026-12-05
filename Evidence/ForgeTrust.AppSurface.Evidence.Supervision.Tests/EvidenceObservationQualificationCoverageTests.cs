using System.ComponentModel;
using System.Text;
using System.Text.Json;
using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Observation.Qualification;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class EvidenceObservationQualificationCoverageTests
{
    private static readonly TimeSpan JobAllowance = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CleanupAllowance = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StoppingAllowance = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CollectionAllowance = TimeSpan.FromSeconds(10);

#if EVIDENCE_ORDINARY_IMAGE
    [Fact]
    public void OrdinaryImageLeavesPrivateQualificationDisabled()
    {
        Assert.Equal(EvidenceNativeQualificationKind.None, EvidenceNativeQualification.Current);
        Assert.False(EvidenceNativeQualification.PeerReplacementEnabled);
        Assert.False(EvidenceNativeQualification.SlotNegativeEnabled);
        Assert.False(EvidenceNativeQualification.ParentReplacementEnabled);
        Assert.False(EvidenceNativeQualification.CancellationEnabled);
        Assert.False(EvidenceNativeQualification.DescendantEnabled);
        Assert.False(EvidenceNativeQualification.PendingStartRaceEnabled);
        Assert.False(EvidenceNativeQualification.WorkerStallEnabled);
        Assert.False(EvidenceNativeQualification.AcceptedBlockedWorkEnabled);
        Assert.False(EvidenceNativeQualification.OwnerDeathAcceptedWorkEnabled);
        Assert.False(EvidenceNativeQualification.N16StopWaitEnabled);
        Assert.False(EvidenceNativeQualification.PendingStartOwnerDeathEnabled);
        Assert.Null(EvidenceNativeQualification.OwnerDeathAcceptedWorkPhaseLine);
        Assert.False(EvidenceNativeQualification.IsOwnerDeathAcceptedWorkPhaseFrame("ready\n"u8));
        Assert.Null(EvidenceNativeQualification.CreateCancellationCheckpoint());
    }
#endif

    [Theory]
    [InlineData("none", nameof(EvidenceAllocationErrorClass.None))]
    [InlineData("out-of-memory", nameof(EvidenceAllocationErrorClass.OutOfMemory))]
    [InlineData("admission", nameof(EvidenceAllocationErrorClass.Admission))]
    [InlineData("io", nameof(EvidenceAllocationErrorClass.Io))]
    [InlineData("access-denied", nameof(EvidenceAllocationErrorClass.AccessDenied))]
    [InlineData("platform", nameof(EvidenceAllocationErrorClass.Unsupported))]
    [InlineData("not-supported", nameof(EvidenceAllocationErrorClass.Unsupported))]
    [InlineData("argument", nameof(EvidenceAllocationErrorClass.Argument))]
    [InlineData("cancelled", nameof(EvidenceAllocationErrorClass.Cancelled))]
    [InlineData("timeout", nameof(EvidenceAllocationErrorClass.Timeout))]
    [InlineData("invalid-operation", nameof(EvidenceAllocationErrorClass.InvalidOperation))]
    [InlineData("unknown", nameof(EvidenceAllocationErrorClass.Unknown))]
    public void CreateAllocationFailureDiagnostic_MapsExceptionsToClosedClasses(
        string errorKind,
        string expectedErrorClass)
    {
        var diagnostic = EvidenceObservationWorkerExecution.CreateAllocationFailureDiagnostic(
            EvidenceAllocationPhase.Allocation,
            EvidenceLinuxArtifactAllocationOperation.OpenSlot,
            EvidenceWorkerStageOutcome.Failed,
            EvidenceWorkerTerminalCode.StageFailed,
            ExceptionFor(errorKind));

        Assert.Equal("evidence-allocation-failure-v1", diagnostic.Schema);
        Assert.Equal(EvidenceAllocationPhase.Allocation, diagnostic.Phase);
        Assert.Equal(EvidenceLinuxArtifactAllocationOperation.OpenSlot, diagnostic.Operation);
        Assert.Equal(EvidenceWorkerStageOutcome.Failed, diagnostic.StageOutcome);
        Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, diagnostic.TerminalCode);
        Assert.Equal(expectedErrorClass, diagnostic.ErrorClass.ToString());
        Assert.DoesNotContain("allocation-test-secret", JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(4095, 4095)]
    [InlineData(0, null)]
    [InlineData(4096, null)]
    public void CreateAllocationFailureDiagnostic_KeepsOnlyBoundedDirectNativeErrno(int nativeError, int? expectedErrno)
    {
        var error = new IOException("allocation-test-secret", new Win32Exception(nativeError));

        var diagnostic = EvidenceObservationWorkerExecution.CreateAllocationFailureDiagnostic(
            EvidenceAllocationPhase.Allocation,
            EvidenceLinuxArtifactAllocationOperation.OpenSlot,
            EvidenceWorkerStageOutcome.Failed,
            EvidenceWorkerTerminalCode.StageFailed,
            error);

        Assert.Equal(expectedErrno, diagnostic.NativeErrno);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(22, 22)]
    [InlineData(38, 38)]
    [InlineData(95, 95)]
    [InlineData(2, null)]
    public void CreateAllocationFailureDiagnostic_KeepsOnlyKnownUnsupportedErrnoForProtectedOperations(
        int nativeError,
        int? expectedErrno)
    {
        var error = new PlatformNotSupportedException("allocation-test-secret", new Win32Exception(nativeError));

        var diagnostic = EvidenceObservationWorkerExecution.CreateAllocationFailureDiagnostic(
            EvidenceAllocationPhase.Allocation,
            EvidenceLinuxArtifactAllocationOperation.OpenParent,
            EvidenceWorkerStageOutcome.Failed,
            EvidenceWorkerTerminalCode.StageFailed,
            error);

        Assert.Equal(expectedErrno, diagnostic.NativeErrno);
    }

    [Theory]
    [InlineData((int)EvidenceLinuxArtifactAllocationOperation.OpenFilesystemRoot, 95)]
    [InlineData((int)EvidenceLinuxArtifactAllocationOperation.CheckParentName, 95)]
    [InlineData((int)EvidenceLinuxArtifactAllocationOperation.OpenSlot, 95)]
    [InlineData((int)EvidenceLinuxArtifactAllocationOperation.CheckSlotName, 95)]
    [InlineData((int)EvidenceLinuxArtifactAllocationOperation.RecheckParentName, 95)]
    [InlineData((int)EvidenceLinuxArtifactAllocationOperation.RetainDescriptors, null)]
    [InlineData((int)EvidenceLinuxArtifactAllocationOperation.None, null)]
    [InlineData((int)EvidenceLinuxArtifactAllocationOperation.CheckPlatform, null)]
    [InlineData((int)EvidenceLinuxArtifactAllocationOperation.Completed, null)]
    public void CreateAllocationFailureDiagnostic_RestrictsUnsupportedErrnoToProtectedOperations(
        int operation,
        int? expectedErrno)
    {
        var error = new PlatformNotSupportedException("allocation-test-secret", new Win32Exception(95));

        var diagnostic = EvidenceObservationWorkerExecution.CreateAllocationFailureDiagnostic(
            EvidenceAllocationPhase.Allocation,
            (EvidenceLinuxArtifactAllocationOperation)operation,
            EvidenceWorkerStageOutcome.Failed,
            EvidenceWorkerTerminalCode.StageFailed,
            error);

        Assert.Equal(expectedErrno, diagnostic.NativeErrno);
    }

    [Fact]
    public void CreateAllocationFailureDiagnostic_NormalizesUndefinedFactsAndSuppressesUnrelatedNativeErrors()
    {
        var invalid = EvidenceObservationWorkerExecution.CreateAllocationFailureDiagnostic(
            (EvidenceAllocationPhase)999,
            (EvidenceLinuxArtifactAllocationOperation)999,
            (EvidenceWorkerStageOutcome)999,
            (EvidenceWorkerTerminalCode)999,
            new IOException("allocation-test-secret", new Win32Exception(95)));
        var nonAllocation = EvidenceObservationWorkerExecution.CreateAllocationFailureDiagnostic(
            EvidenceAllocationPhase.BeforeAllocation,
            EvidenceLinuxArtifactAllocationOperation.OpenParent,
            EvidenceWorkerStageOutcome.Failed,
            EvidenceWorkerTerminalCode.StageFailed,
            new IOException("allocation-test-secret", new Win32Exception(95)));
        var validation = EvidenceObservationWorkerExecution.CreateAllocationFailureDiagnostic(
            EvidenceAllocationPhase.Allocation,
            EvidenceLinuxArtifactAllocationOperation.ValidateArguments,
            EvidenceWorkerStageOutcome.Failed,
            EvidenceWorkerTerminalCode.StageFailed,
            new IOException("allocation-test-secret", new Win32Exception(95)));

        Assert.Equal(EvidenceAllocationPhase.None, invalid.Phase);
        Assert.Equal(EvidenceLinuxArtifactAllocationOperation.None, invalid.Operation);
        Assert.Equal(EvidenceWorkerStageOutcome.Failed, invalid.StageOutcome);
        Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, invalid.TerminalCode);
        Assert.Null(invalid.NativeErrno);
        Assert.Null(nonAllocation.NativeErrno);
        Assert.Null(validation.NativeErrno);
    }

    [Fact]
    public async Task ReportAllocationFailure_WaitsForOwnedExitAndIgnoresOptionalSinkFailure()
    {
        var execution = CreateExecution();
        execution.LatchFailure();
        var reports = new List<EvidenceAllocationFailureDiagnostic>();

        EvidenceObservationWorkerExecution.ReportAllocationFailure(
            execution,
            EvidenceWorkerStageOutcome.Failed,
            EvidenceAllocationPhase.Allocation,
            EvidenceLinuxArtifactAllocationOperation.OpenSlot,
            reports.Add);
        Assert.Empty(reports);

        await execution.StopAndDisposeAsync();
        EvidenceObservationWorkerExecution.ReportAllocationFailure(
            execution,
            EvidenceWorkerStageOutcome.Failed,
            EvidenceAllocationPhase.Allocation,
            EvidenceLinuxArtifactAllocationOperation.OpenSlot,
            diagnosticSink: null);

        EvidenceObservationWorkerExecution.ReportAllocationFailure(
            execution,
            EvidenceWorkerStageOutcome.Passed,
            EvidenceAllocationPhase.Allocation,
            EvidenceLinuxArtifactAllocationOperation.OpenSlot,
            reports.Add);
        EvidenceObservationWorkerExecution.ReportAllocationFailure(
            execution,
            EvidenceWorkerStageOutcome.Failed,
            EvidenceAllocationPhase.Allocation,
            EvidenceLinuxArtifactAllocationOperation.OpenSlot,
            static _ => throw new InvalidOperationException("diagnostic sink failed"));
        EvidenceObservationWorkerExecution.ReportAllocationFailure(
            execution,
            EvidenceWorkerStageOutcome.Failed,
            EvidenceAllocationPhase.Allocation,
            EvidenceLinuxArtifactAllocationOperation.OpenSlot,
            reports.Add);

        var report = Assert.Single(reports);
        Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, report.TerminalCode);
        Assert.Equal(EvidenceAllocationErrorClass.None, report.ErrorClass);
    }

    [Fact]
    public async Task ReportJoinedWorkerFailureUsesTheLatchedCauseAndIgnoresSinkFailure()
    {
        var execution = CreateExecution();
        var original = new IOException("unpublished worker detail");
        var outer = new PlatformNotSupportedException("unpublished outer detail");
        var phase = LinuxObservationWorkerPhase.Allocate;
        using var output = new StringWriter();

        await EvidenceObservationWorkerExecution.ReportJoinedWorkerFailureAsync(execution, phase, outer, output);
        Assert.Empty(output.ToString());

        var stage = await execution.ExecuteAsync(EvidenceRunStage.Resource, TimeSpan.FromSeconds(2),
            _ => ValueTask.FromException<int>(original));
        Assert.Equal(EvidenceWorkerStageOutcome.Failed, stage.Outcome);
        await execution.StopAndDisposeAsync();

        var closedOutput = new StringWriter();
        closedOutput.Dispose();
        await EvidenceObservationWorkerExecution.ReportJoinedWorkerFailureAsync(execution, phase, outer, closedOutput);
        await EvidenceObservationWorkerExecution.ReportJoinedWorkerFailureAsync(execution, phase, outer, output);

        Assert.Same(original, execution.TerminalException);
#if EVIDENCE_ORDINARY_IMAGE || EVIDENCE_PRIVATE_N12
        Assert.Equal(LinuxObservationWorkerFailure.Mark(phase, EvidenceNativeObservationErrorKind.Io) + Environment.NewLine,
            output.ToString());
#else
        Assert.Empty(output.ToString());
#endif
    }

    [Fact]
    public async Task ReportJoinedWorkerFailureUsesTheOuterCauseWhenNoStageLatchedAFailure()
    {
        var execution = CreateExecution();
        await execution.StopAndDisposeAsync();
        var phase = LinuxObservationWorkerPhase.Allocate;
        using var output = new StringWriter();

        await EvidenceObservationWorkerExecution.ReportJoinedWorkerFailureAsync(execution, phase,
            new PlatformNotSupportedException("unpublished outer detail"), output);

#if EVIDENCE_ORDINARY_IMAGE || EVIDENCE_PRIVATE_N12
        Assert.Equal(LinuxObservationWorkerFailure.Mark(phase, EvidenceNativeObservationErrorKind.Unsupported) + Environment.NewLine,
            output.ToString());
#else
        Assert.Empty(output.ToString());
#endif
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedAllocationRetainsItsHandlesUntilTheOriginalStageAndDisposerJoin(bool hasCheckpoint)
    {
        using var root = OpenOwnedOutputFile();
        using var checkpoint = hasCheckpoint ? OpenOwnedOutputFile() : null;
        var rootHandle = root.SafeFileHandle;
        var checkpointHandle = checkpoint?.SafeFileHandle;
        using var diagnostic = new StringWriter();
        var execution = CreateExecution();
        var original = new IOException("unpublished allocation exception");
        var stageEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDisposer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guard = TimeSpan.FromSeconds(5);
        Assert.True(execution.RegisterDisposer(async _ =>
        {
            disposerEntered.SetResult();
            await releaseDisposer.Task;
        }));
        var stage = execution.ExecuteAsync<int>(EvidenceRunStage.Admission, TimeSpan.FromSeconds(10), async _ =>
        {
            stageEntered.SetResult();
            await releaseStage.Task;
            throw original;
        }).AsTask();

        var failure = Task.CompletedTask;
        try
        {
            await stageEntered.Task.WaitAsync(guard);
            await EvidenceObservationWorkerExecution.DisposeSettledWorkerOutputAsync(execution, root, checkpoint);
            Assert.False(rootHandle.IsClosed);
            Assert.False(checkpointHandle?.IsClosed == true);

            releaseStage.SetResult();
            Assert.Equal(EvidenceWorkerStageOutcome.Failed, (await stage.WaitAsync(guard)).Outcome);
            failure = EvidenceObservationWorkerExecution.StopAndReportWorkerFailureAsync(execution,
                LinuxObservationWorkerPhase.Allocate, new InvalidOperationException("outer"), diagnostic).AsTask();
            await disposerEntered.Task.WaitAsync(guard);
            Assert.False(failure.IsCompleted);
            Assert.Empty(diagnostic.ToString());
            await EvidenceObservationWorkerExecution.DisposeSettledWorkerOutputAsync(execution, root, checkpoint);
            Assert.False(rootHandle.IsClosed);
            Assert.False(checkpointHandle?.IsClosed == true);
        }
        finally
        {
            releaseStage.TrySetResult();
            releaseDisposer.TrySetResult();
            await stage.WaitAsync(guard);
            await failure.WaitAsync(guard);
        }

        await EvidenceObservationWorkerExecution.DisposeSettledWorkerOutputAsync(execution, root, checkpoint);
        Assert.True(rootHandle.IsClosed);
        Assert.Equal(hasCheckpoint, checkpointHandle?.IsClosed == true);
        Assert.Same(original, execution.TerminalException);
        var expected = EvidenceNativeQualification.Current == EvidenceNativeQualificationKind.None
            || EvidenceNativeQualification.DescendantEnabled
            ? LinuxObservationWorkerFailure.Mark(LinuxObservationWorkerPhase.Allocate, EvidenceNativeObservationErrorKind.Io)
                + Environment.NewLine
            : string.Empty;
        Assert.Equal(expected, diagnostic.ToString());
    }

    [Fact]
    public async Task ProtectedCollectionWaitsForTheOriginalDisposerAndReturnsItsResult()
    {
        var execution = CreateExecution();
        var budget = CreateCollectionBudget();
        var disposalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(execution.RegisterDisposer(async _ =>
        {
            disposalStarted.SetResult();
            await releaseDisposal.Task;
        }));
        var preparation = EvidenceObservationWorkerExecution.StopAndOpenCollectionAsync(execution, budget,
            static () => throw new InvalidOperationException("Successful cleanup must preserve admission.")).AsTask();
        try
        {
            await disposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(preparation.IsCompleted);
            Assert.Equal(TimeSpan.Zero, budget.CollectionRemaining);
        }
        finally
        {
            releaseDisposal.TrySetResult();
            await preparation.WaitAsync(TimeSpan.FromSeconds(5));
        }

        var settlement = await preparation;
        var expected = new object();
        var result = await EvidenceObservationWorkerExecution.CollectProtectedResultAsync(
            execution, budget, _ => ValueTask.FromResult(expected));

        Assert.True(settlement.OwnedWorkStopped);
        Assert.True(settlement.CleanupCompleted);
        Assert.Same(expected, result);
        Assert.True(execution.CollectionCompleted);
        Assert.Equal(TimeSpan.Zero, budget.CollectionRemaining);
    }

    [Fact]
    public async Task FailedDisposerRevokesAdmissionAfterOwnedExit()
    {
        var execution = CreateExecution();
        var original = new IOException("original disposer failure");
        Assert.True(execution.RegisterDisposer(_ => ValueTask.FromException(original)));
        var failureLatches = 0;
        var settlement = await EvidenceObservationWorkerExecution.StopAndOpenCollectionAsync(
            execution, CreateCollectionBudget(), () =>
            {
                Assert.True(execution.OwnWorkStopped);
                failureLatches++;
            });

        Assert.True(settlement.OwnedWorkStopped);
        Assert.False(settlement.CleanupCompleted);
        Assert.Equal(1, failureLatches);
        Assert.Equal(EvidenceWorkerTerminalCode.CleanupFailed, execution.TerminalCode);
        Assert.Same(original, execution.TerminalException);
    }

    [Fact]
    public async Task ProtectedCollectionRejectsACleanupWindowThatIsAlreadyOpen()
    {
        var execution = CreateExecution();
        var budget = CreateCollectionBudget();
        Assert.True(budget.TryAbandonStagesAndBeginCleanup(stageClosed: true));

        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            EvidenceObservationWorkerExecution.StopAndOpenCollectionAsync(execution, budget,
                static () => throw new InvalidOperationException("Cleanup did not start.")).AsTask());

        Assert.StartsWith("ASEVD421: The protected cleanup reserve is exhausted.", error.Message, StringComparison.Ordinal);
        Assert.False(execution.OwnWorkStopped);
        Assert.Equal(TimeSpan.Zero, budget.CollectionRemaining);
    }

    [Fact]
    public async Task ProtectedCollectionRejectsWhenTheOuterCleanupWindowExpiresBeforeTheDisposerJoins()
    {
        var execution = CreateExecution();
        var budgetClock = new CollectionBudgetClock();
        var budget = CreateCollectionBudget(budgetClock);
        Assert.True(execution.RegisterDisposer(_ =>
        {
            budgetClock.Advance(CleanupAllowance);
            return ValueTask.CompletedTask;
        }));

        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            EvidenceObservationWorkerExecution.StopAndOpenCollectionAsync(execution, budget,
                static () => throw new InvalidOperationException("The worker cleanup itself succeeded.")).AsTask());

        Assert.StartsWith("ASEVD421: The protected final collection reserve is exhausted.", error.Message, StringComparison.Ordinal);
        Assert.True(execution.OwnWorkStopped);
        Assert.True(execution.CleanupCompleted);
        Assert.Equal(TimeSpan.Zero, budget.CollectionRemaining);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProtectedCollectionRejectsMissingOrFailedResultsAndClosesItsWindow(bool missing)
    {
        var execution = CreateExecution();
        var budget = CreateCollectionBudget();
        await EvidenceObservationWorkerExecution.StopAndOpenCollectionAsync(execution, budget,
            static () => throw new InvalidOperationException("Cleanup should succeed."));

        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            EvidenceObservationWorkerExecution.CollectProtectedResultAsync<object>(execution, budget, _ => missing
                ? ValueTask.FromResult<object>(null!)
                : ValueTask.FromException<object>(new IOException("collection failed"))).AsTask());

        Assert.StartsWith("ASEVD410: Final collection failed;", error.Message, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.Zero, budget.CollectionRemaining);
    }

    [Fact]
    public async Task FixedInputFactory_RegistersOneDisposerAndWritesMarkersAtTheirLifecyclePoints()
    {
        var execution = CreateExecution();
        var factory = new EvidenceFixedSynchronousInputFactory();
        using var writer = new StringWriter();

        Assert.True(factory.RegisterDisposer(execution, writer));
        Assert.False(factory.RegisterDisposer(execution, writer));
        Assert.Equal("FIXTURE_N11_DISPOSER_ARMED" + Environment.NewLine, writer.ToString());

        Assert.True(await execution.StopAndDisposeAsync());
        factory.WriteInputFactoryEnteredMarker(writer);

        Assert.Equal(
            "FIXTURE_N11_DISPOSER_ARMED" + Environment.NewLine
                + "FIXTURE_N11_DISPOSER_INVOKED" + Environment.NewLine
                + "FIXTURE_N11_INPUT_FACTORY_ENTERED" + Environment.NewLine,
            writer.ToString());
    }

    [Fact]
    public async Task FixedInputFactory_DoesNotArmMarkerWhenLifecycleRejectsDisposer()
    {
        var execution = CreateExecution();
        Assert.True(await execution.StopAndDisposeAsync());
        var factory = new EvidenceFixedSynchronousInputFactory();
        using var writer = new StringWriter();

        Assert.False(factory.RegisterDisposer(execution, writer));
        Assert.False(factory.RegisterDisposer(execution, writer));
        Assert.Empty(writer.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OriginalCancellationCheckpoint_DistinguishesCallerCancellationFromAHostSelectedStop(bool callerCancelled)
    {
        var checkpoint = new EvidenceOriginalCancellationCheckpoint();
        var selectedPhase = EvidenceOriginalCancellationCheckpoint.SelectedPhase;
        var otherPhase = selectedPhase == EvidenceOriginalCancellationPhase.BeforeAllocation
            ? EvidenceOriginalCancellationPhase.BeforeActivation
            : EvidenceOriginalCancellationPhase.BeforeAllocation;
        var execution = CreateExecution();
        using var caller = new CancellationTokenSource();
        using var error = new MemoryStream();
        var frameWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var testGuard = TimeSpan.FromSeconds(10);

        await checkpoint.WaitAtAsync(otherPhase, error, default, caller.Token);
        Assert.Equal(0, error.Length);

        var stage = execution.ExecuteAsync(EvidenceRunStage.Resource, TimeSpan.FromMinutes(1), async token =>
        {
            var waiting = checkpoint.WaitAtAsync(selectedPhase, error, token, caller.Token);
            frameWritten.TrySetResult();
            await waiting;
            token.ThrowIfCancellationRequested();
            return true;
        }, caller.Token).AsTask();

        try
        {
            await frameWritten.Task.WaitAsync(testGuard);
            var frame = error.ToArray();
            Assert.Equal((byte)'\n', frame[^1]);
            using var document = JsonDocument.Parse(frame);
            Assert.Equal("issue779-cancellation-phase-v1", document.RootElement.GetProperty("schema").GetString());
            Assert.Equal(selectedPhase.ToString(), document.RootElement.GetProperty("phase").GetString());
            Assert.False(document.RootElement.GetProperty("native_authority").GetBoolean());
            Assert.Throws<InvalidOperationException>(() => checkpoint.ObserveJoined(execution));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                checkpoint.WaitAtAsync(selectedPhase, error, default, caller.Token).AsTask());
        }
        finally
        {
            if (callerCancelled)
                caller.Cancel();
            else
                await execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.DeadlineExceeded).AsTask().WaitAsync(testGuard);
            await stage.WaitAsync(testGuard);
        }

        Assert.Equal(callerCancelled ? EvidenceWorkerStageOutcome.Cancelled : EvidenceWorkerStageOutcome.Failed,
            (await stage).Outcome);
        var reports = new List<EvidenceOriginalCancellationObservation>();
        checkpoint.ReportJoined(execution, null);
        checkpoint.ReportJoined(execution, static _ => throw new IOException("diagnostic sink closed"));
        checkpoint.ReportJoined(execution, reports.Add);
        var report = Assert.Single(reports);
        Assert.True(report.OwnWorkStopped);
        Assert.Equal(callerCancelled, report.CallerTokenCancelled);
        Assert.Equal(callerCancelled, report.LifecycleCallerCancelled);
        Assert.Equal(callerCancelled ? EvidenceWorkerTerminalCode.CallerCancelled : EvidenceWorkerTerminalCode.DeadlineExceeded,
            execution.TerminalCode);

        using var detached = JsonDocument.Parse(EvidenceOriginalCancellationCheckpoint.Encode(report));
        Assert.Equal("issue779-original-cancellation-v1", detached.RootElement.GetProperty("schema").GetString());
        Assert.Equal(report.Case, detached.RootElement.GetProperty("case").GetString());
        Assert.False(detached.RootElement.GetProperty("nativeAuthority").GetBoolean());
        Assert.Throws<InvalidOperationException>(() =>
            EvidenceOriginalCancellationCheckpoint.Encode(report with { OwnWorkStopped = false }));
        Assert.Throws<InvalidOperationException>(() =>
            EvidenceOriginalCancellationCheckpoint.Encode(report with { Phase = otherPhase.ToString() }));
        Assert.Throws<InvalidOperationException>(() =>
            EvidenceOriginalCancellationCheckpoint.Encode(report with { Case = "N16" }));
    }

    [Fact]
    public async Task OriginalCancellationCheckpoint_DoesNotReportAnUnclaimedPhaseAfterTheLifecycleJoins()
    {
        var execution = CreateExecution();
        var checkpoint = new EvidenceOriginalCancellationCheckpoint();
        Assert.True(await execution.StopAndDisposeAsync());

        var reports = new List<EvidenceOriginalCancellationObservation>();
        checkpoint.ReportJoined(execution, reports.Add);

        Assert.Empty(reports);
    }

    [Fact]
    public async Task OriginalCancellationCheckpoint_DoesNotReportWhenPhaseTransferFails()
    {
        var checkpoint = new EvidenceOriginalCancellationCheckpoint();
        var execution = CreateExecution();
        using var stage = new CancellationTokenSource();
        using var error = new MemoryStream();
        error.Close();

        var waiting = checkpoint.WaitAtAsync(
            EvidenceOriginalCancellationCheckpoint.SelectedPhase, error, stage.Token, default).AsTask();
        var completedBeforeStageCancellation = waiting.IsCompleted;
        stage.Cancel();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(completedBeforeStageCancellation);

        Assert.True(await execution.StopAndDisposeAsync());
        Assert.Throws<InvalidOperationException>(() => checkpoint.ObserveJoined(execution));
        var reports = new List<EvidenceOriginalCancellationObservation>();
        checkpoint.ReportJoined(execution, reports.Add);
        Assert.Empty(reports);
    }

    [Fact]
    public void N07PrecleanupFault_CapturesOnlyTheFirstClosedDiagnosticAndReturnsCopies()
    {
        var fault = new EvidenceN07PrecleanupFault();
        fault.Capture(EvidenceLinuxArtifactAllocationOperation.OpenSlot, new IOException("allocation-test-secret"));
        var firstCopy = Assert.IsType<byte[]>(fault.Bytes);
        fault.Capture(EvidenceLinuxArtifactAllocationOperation.CreateSlot, new ArgumentException("later-secret"));
        Array.Fill(firstCopy, (byte)0);
        var retained = Assert.IsType<byte[]>(fault.Bytes);

        Assert.NotEqual(firstCopy, retained);
        Assert.InRange(retained.Length, 1, EvidenceN07PrecleanupFault.MaximumJsonBytes);
        Assert.DoesNotContain("allocation-test-secret", Encoding.UTF8.GetString(retained), StringComparison.Ordinal);
        Assert.DoesNotContain("later-secret", Encoding.UTF8.GetString(retained), StringComparison.Ordinal);

        using var document = JsonDocument.Parse(retained);
        var value = document.RootElement;
        Assert.Equal("issue779-n07-precleanup-allocation-fault-v1", value.GetProperty("schema").GetString());
        Assert.Equal("Allocation", value.GetProperty("phase").GetString());
        Assert.Equal("OpenSlot", value.GetProperty("operation").GetString());
        Assert.Equal("Io", value.GetProperty("error_family").GetString());
        Assert.False(value.GetProperty("terminal_observed").GetBoolean());
        Assert.False(value.GetProperty("native_authority").GetBoolean());
        Assert.False(value.GetProperty("native_acceptance").GetBoolean());
    }

    [Fact]
    public async Task N07PrecleanupTransfer_RejectsWithoutACapturedAllocationFault()
    {
        var fault = new EvidenceN07PrecleanupFault();

        Assert.Null(fault.Bytes);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fault.WriteBeforeRethrowAsync(default));

        Assert.Equal("N07 precleanup transfer rejected.", error.Message);
    }

    [Fact]
    public async Task N07PrecleanupTransfer_PreservesOriginalCancellation()
    {
        var fault = new EvidenceN07PrecleanupFault();
        fault.Capture(EvidenceLinuxArtifactAllocationOperation.OpenSlot, new IOException());
        using var stage = new CancellationTokenSource();
        stage.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fault.WriteBeforeRethrowAsync(stage.Token));

        Assert.Equal(stage.Token, error.CancellationToken);
        Assert.NotNull(fault.Bytes);
    }

    [Fact]
    public async Task PrecleanupAllocationReportRetainsTheFaultWhenItsOriginalWriteIsCancelled()
    {
        var fault = new EvidenceN07PrecleanupFault();
        var original = new IOException("unpublished allocation exception");
        using var stage = new CancellationTokenSource();
        stage.Cancel();

        await EvidenceObservationWorkerExecution.ReportPrecleanupAllocationFaultAsync(null,
            EvidenceLinuxArtifactAllocationOperation.OpenSlot, original, stage.Token);
        await EvidenceObservationWorkerExecution.ReportPrecleanupAllocationFaultAsync(fault,
            EvidenceLinuxArtifactAllocationOperation.OpenSlot, original, stage.Token);

        using var projection = JsonDocument.Parse(Assert.IsType<byte[]>(fault.Bytes));
        Assert.Equal("OpenSlot", projection.RootElement.GetProperty("operation").GetString());
        Assert.Equal("Io", projection.RootElement.GetProperty("error_family").GetString());
        Assert.DoesNotContain(original.Message, projection.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkerCommand_RejectsMissingControlChannelBeforeExecution()
    {
        using var console = new FakeInMemoryConsole();
        var command = new EvidenceWorkerCommand { ControlChannel = " " };

        var error = await Assert.ThrowsAsync<CommandException>(async () => await command.ExecuteAsync(console));

        Assert.Contains("ASEVD402", error.Message, StringComparison.Ordinal);
        Assert.Empty(console.ReadOutputString());
        Assert.Empty(console.ReadErrorString());
    }

    [Fact]
    public void WorkerCommand_EncodesAllocationDiagnosticAsOneBoundedClosedLine()
    {
        using var console = new FakeInMemoryConsole();
        var diagnostic = EvidenceObservationWorkerExecution.CreateAllocationFailureDiagnostic(
            EvidenceAllocationPhase.Allocation,
            EvidenceLinuxArtifactAllocationOperation.OpenSlot,
            EvidenceWorkerStageOutcome.Failed,
            EvidenceWorkerTerminalCode.StageFailed,
            new IOException("allocation-test-secret"));

        EvidenceWorkerCommand.WriteAllocationDiagnostic(console, diagnostic);

        var output = console.ReadErrorString();
        Assert.EndsWith(Environment.NewLine, output, StringComparison.Ordinal);
        var line = output[..^Environment.NewLine.Length];
        Assert.InRange(Encoding.UTF8.GetByteCount(line) + 1, 1, 1024);
        Assert.DoesNotContain("allocation-test-secret", output, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(line);
        Assert.Equal("evidence-allocation-failure-v1", document.RootElement.GetProperty("schema").GetString());
        Assert.Equal("Allocation", document.RootElement.GetProperty("phase").GetString());
        Assert.Equal("OpenSlot", document.RootElement.GetProperty("operation").GetString());
        Assert.Equal("Io", document.RootElement.GetProperty("errorClass").GetString());
    }

    private static Exception? ExceptionFor(string errorKind) => errorKind switch
    {
        "none" => null,
        "out-of-memory" => new OutOfMemoryException("allocation-test-secret"),
        "admission" => new EvidenceAdmissionException("ASEVD403", "allocation-test-secret"),
        "io" => new IOException("allocation-test-secret"),
        "access-denied" => new UnauthorizedAccessException("allocation-test-secret"),
        "platform" => new PlatformNotSupportedException("allocation-test-secret"),
        "not-supported" => new NotSupportedException("allocation-test-secret"),
        "argument" => new ArgumentException("allocation-test-secret"),
        "cancelled" => new OperationCanceledException("allocation-test-secret"),
        "timeout" => new TimeoutException("allocation-test-secret"),
        "invalid-operation" => new InvalidOperationException("allocation-test-secret"),
        "unknown" => new Exception("allocation-test-secret"),
        _ => throw new ArgumentOutOfRangeException(nameof(errorKind)),
    };

    private static EvidenceWorkerExecution CreateExecution() => new(
        new QualificationTestSupervisor(),
        TimeProvider.System,
        JobAllowance,
        CleanupAllowance,
        StoppingAllowance,
        fatalTermination: static message => new InvalidOperationException(message));

    private static FileStream OpenOwnedOutputFile() =>
        new(TestPathUtils.PathUnder(Path.GetTempPath(), $"appsurface-worker-output-{Guid.NewGuid():N}"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 4096, FileOptions.DeleteOnClose);

    private static EvidenceRunTimeBudget CreateCollectionBudget(TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        Assert.True(EvidenceRunTimeBudget.TryCreateFromAllowance(clock, JobAllowance, clock.GetTimestamp(), [],
            collection: CollectionAllowance, cleanup: CleanupAllowance, stopping: StoppingAllowance, out var budget));
        return Assert.IsType<EvidenceRunTimeBudget>(budget);
    }

    private sealed class CollectionBudgetClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }

}

internal sealed class QualificationTestSupervisor : IEvidenceExecutionSupervisor
{
    public bool IsArmed => true;
    public string RunId => "qualification-coverage-test";

    public void CloseAdmission() { }

    public ValueTask RequestStopAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;

    public ValueTask WaitForOwnedExitAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;
}
