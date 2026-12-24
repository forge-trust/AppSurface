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
        Assert.Equal(LinuxObservationWorkerFailure.Mark(phase, EvidenceNativeObservationErrorKind.Io) + Environment.NewLine,
            output.ToString());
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

        Assert.Equal(LinuxObservationWorkerFailure.Mark(phase, EvidenceNativeObservationErrorKind.Unsupported) + Environment.NewLine,
            output.ToString());
    }

    [Fact]
    public async Task FailedAllocationRetainsItsOutputUntilTheOriginalStageAndDisposerJoin()
    {
        using var root = OpenOwnedOutputFile();
        var rootHandle = root.SafeFileHandle;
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
            await EvidenceObservationWorkerExecution.DisposeSettledWorkerOutputAsync(execution, root);
            Assert.False(rootHandle.IsClosed);

            releaseStage.SetResult();
            Assert.Equal(EvidenceWorkerStageOutcome.Failed, (await stage.WaitAsync(guard)).Outcome);
            failure = EvidenceObservationWorkerExecution.StopAndReportWorkerFailureAsync(execution,
                LinuxObservationWorkerPhase.Allocate, new InvalidOperationException("outer"), diagnostic).AsTask();
            await disposerEntered.Task.WaitAsync(guard);
            Assert.False(failure.IsCompleted);
            Assert.Empty(diagnostic.ToString());
            await EvidenceObservationWorkerExecution.DisposeSettledWorkerOutputAsync(execution, root);
            Assert.False(rootHandle.IsClosed);
        }
        finally
        {
            releaseStage.TrySetResult();
            releaseDisposer.TrySetResult();
            await stage.WaitAsync(guard);
            await failure.WaitAsync(guard);
        }

        await EvidenceObservationWorkerExecution.DisposeSettledWorkerOutputAsync(execution, root);
        Assert.True(rootHandle.IsClosed);
        Assert.Same(original, execution.TerminalException);
        var expected = LinuxObservationWorkerFailure.Mark(LinuxObservationWorkerPhase.Allocate,
            EvidenceNativeObservationErrorKind.Io) + Environment.NewLine;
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

    [Theory]
    [InlineData(3, 5, 3)]
    [InlineData(7, 5, 5)]
    [InlineData(5, 5, 5)]
    public void FinalStoppingAllowanceIsBoundedByTheOriginalJobAndStoppingLimit(
        int jobRemainingSeconds, int stoppingLimitSeconds, int expectedSeconds)
    {
        var allowance = EvidenceObservationWorkerExecution.GetFinalStoppingAllowance(
            TimeSpan.FromSeconds(jobRemainingSeconds), TimeSpan.FromSeconds(stoppingLimitSeconds));

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), allowance);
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
    public async Task SlotCollisionPreservesTheActualWorkerDiagnosticAndFirstFaultAcrossStop()
    {
        var execution = CreateExecution();
        var collision = new IOException("private path", new Win32Exception(17));
        var stage = await execution.ExecuteAsync(EvidenceRunStage.Admission, TimeSpan.FromSeconds(2),
            _ => ValueTask.FromException<int>(collision));
        using var console = new FakeInMemoryConsole();
        EvidenceObservationWorkerExecution.ReportAllocationFailure(execution, stage.Outcome,
            EvidenceAllocationPhase.Allocation, EvidenceLinuxArtifactAllocationOperation.CreateSlot,
            diagnostic => EvidenceWorkerCommand.WriteAllocationDiagnostic(console, diagnostic));

        var terminal = new EvidenceAdmissionException("ASEVD409", "Fresh output allocation or activation failed.");
        await EvidenceObservationWorkerExecution.StopAndReportWorkerFailureAsync(
            execution, LinuxObservationWorkerPhase.Allocate, terminal, console.Error);
        await console.Error.WriteLineAsync(terminal.Message);

        var bytes = Encoding.UTF8.GetBytes(console.ReadErrorString().ReplaceLineEndings("\n"));
        var output = new SupervisionOutputReceipt(
            new(0, [], true, SupervisionOutputFailure.None),
            new(bytes.Length, [.. bytes], true, SupervisionOutputFailure.None),
            bytes.Length, 65536, SupervisionOutputFailure.None, false, false);
        using var record = JsonDocument.Parse(LinuxSlotNegativeObservation.EncodeJoinedOutput("N05", output));
        Assert.Equal(bytes, record.RootElement.GetProperty("stderr_base64").GetBytesFromBase64());
        Assert.Same(collision, execution.TerminalException);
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

    [Theory]
    [InlineData("N08", "BeforeAllocation",
        "{\"schema\":\"issue779-cancellation-phase-v1\",\"case\":\"N08\",\"phase\":\"BeforeAllocation\",\"native_authority\":false}\n")]
    [InlineData("N09", "BeforeActivation",
        "{\"schema\":\"issue779-cancellation-phase-v1\",\"case\":\"N09\",\"phase\":\"BeforeActivation\",\"native_authority\":false}\n")]
    public async Task PrivateCancellationWaitUsesTheOriginalCallerTokenAndReturnsOnlyAfterJoin(
        string caseName, string phaseName, string expectedFrame)
    {
        using var callerCancellation = new CancellationTokenSource();
        var guard = TimeSpan.FromSeconds(5);
        using var output = new SignallingTextWriter();
        var phase = Enum.Parse<EvidenceAllocationPhase>(phaseName);
        var execution = CreateExecution();
        var stage = execution.ExecuteAsync<string>(EvidenceRunStage.Admission, TimeSpan.FromSeconds(10), async token =>
        {
            await EvidenceObservationWorkerExecution.WaitForPrivateCancellationAsync(
                caseName, phase, token, output);
            return "unreachable";
        }, callerCancellation.Token).AsTask();

        (EvidenceWorkerStageOutcome Outcome, string? Value) result;
        try
        {
            await output.Written.WaitAsync(guard);
            Assert.Equal(expectedFrame, output.ToString());
            Assert.False(stage.IsCompleted);
        }
        finally
        {
            callerCancellation.Cancel();
            result = await stage.WaitAsync(guard);
        }

        Assert.Equal(EvidenceWorkerStageOutcome.Cancelled, result.Outcome);
        Assert.Null(result.Value);
        Assert.True(callerCancellation.IsCancellationRequested);
        Assert.True(execution.OwnWorkStopped);
        Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, execution.TerminalCode);

        var operation = caseName == "N08"
            ? EvidenceLinuxArtifactAllocationOperation.None
            : EvidenceLinuxArtifactAllocationOperation.Completed;
        var diagnostic = EvidenceObservationWorkerExecution.CreateAllocationFailureDiagnostic(
            phase, operation, result.Outcome, execution.TerminalCode, execution.TerminalException);
        Assert.Equal(EvidenceWorkerStageOutcome.Cancelled, diagnostic.StageOutcome);
        Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, diagnostic.TerminalCode);
        Assert.Equal(EvidenceAllocationErrorClass.Cancelled, diagnostic.ErrorClass);
    }

    [Theory]
    [InlineData("N08", "BeforeActivation")]
    [InlineData("N09", "BeforeAllocation")]
    [InlineData("other", "BeforeAllocation")]
    public async Task PrivateCancellationWaitRejectsAnyUnselectedCaseOrPhase(
        string caseName, string phaseName)
    {
        using var output = new StringWriter();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var phase = Enum.Parse<EvidenceAllocationPhase>(phaseName);

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            EvidenceObservationWorkerExecution.WaitForPrivateCancellationAsync(
                caseName, phase, guard.Token, output).AsTask());

        Assert.Equal("phase", error.ParamName);
        Assert.Empty(output.ToString());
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

    private sealed class SignallingTextWriter : StringWriter
    {
        private readonly TaskCompletionSource _written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Written => _written.Task;

        public override Task WriteAsync(string? value)
        {
            Write(value);
            _written.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class CollectionBudgetClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }

}

/// <summary>Supplies an armed test lease and acknowledges stop and exit without starting a real worker.</summary>
internal sealed class QualificationTestSupervisor : IEvidenceExecutionSupervisor
{
    private readonly TaskCompletionSource _admissionClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Signals the first admission closure. Owned callbacks may still be running at this point.</summary>
    internal Task AdmissionClosed => _admissionClosed.Task;

    public bool IsArmed => true;
    public bool HasCurrentCollectionLease => IsArmed;
    public string RunId => "qualification-coverage-test";

    public void CloseAdmission() => _admissionClosed.TrySetResult();

    public ValueTask RequestStopAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;

    public ValueTask WaitForOwnedExitAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;
}
