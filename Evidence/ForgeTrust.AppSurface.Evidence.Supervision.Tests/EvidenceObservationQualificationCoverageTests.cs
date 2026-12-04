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

    private sealed class QualificationTestSupervisor : IEvidenceExecutionSupervisor
    {
        public bool IsArmed => true;
        public string RunId => "qualification-coverage-test";

        public void CloseAdmission() { }

        public ValueTask RequestStopAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;

        public ValueTask WaitForOwnedExitAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;
    }
}
