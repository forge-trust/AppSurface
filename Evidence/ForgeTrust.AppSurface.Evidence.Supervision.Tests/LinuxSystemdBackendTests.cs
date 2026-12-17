using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Testing;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class LinuxSystemdBackendTests
{
    [Fact]
    public void CancelledDeadlineDoesNotCreateOrSubmitAnOperation()
    {
        using var deadline = new CancellationTokenSource();
        deadline.Cancel();
        var submitted = false;
        var aborted = false;
        var error = Assert.Throws<OperationCanceledException>(() =>
        {
            _ = SupervisionOperationJoin.RunAsync(() =>
            {
                submitted = true;
                return Task.FromResult(1);
            }, () => aborted = true, deadline.Token);
        });
        Assert.Equal(deadline.Token, error.CancellationToken);
        Assert.False(submitted);
        Assert.False(aborted);
    }

    [Theory]
    [InlineData(0, "owner")]
    [InlineData(1, "worker")]
    [InlineData(2, "producer")]
    [InlineData(3, "application")]
    [InlineData(4, "utility")]
    public void UnitNamesUseOnlyTheClosedRoleAndRunIdentity(int role, string label)
    {
        var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var unit = LinuxUnitName.Create((LinuxUnitRole)role, id);
        Assert.Equal((LinuxUnitRole)role, unit.Role);
        Assert.Equal(id, unit.RunId);
        Assert.Equal($"appsurface-evidence-{label}-00112233445566778899aabbccddeeff.service", unit.Value);
        Assert.Throws<EvidenceAdmissionException>(() => LinuxUnitName.Create((LinuxUnitRole)role, Guid.Empty));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    public void AnUnknownRoleCannotSelectAnotherUnit(int role) =>
        Assert.Throws<EvidenceAdmissionException>(() => LinuxUnitName.Create((LinuxUnitRole)role, Guid.NewGuid()));

    [Fact]
    public void ReplyHeaderAllowsTheSelectedSenderAndSignature()
    {
        LinuxSystemdBackend.RequireReplyField(":1.7", ":1.7");
        LinuxSystemdBackend.RequireReplyField("a{sv}", "a{sv}");
    }

    [Theory]
    [InlineData(null, ":1.7")]
    [InlineData(":1.8", ":1.7")]
    [InlineData("org.freedesktop.systemd1", ":1.7")]
    [InlineData(null, "a{sv}")]
    [InlineData("s", "a{sv}")]
    public void ReplyHeaderRejectsMissingOrUnexpectedSenderOrSignature(string? value, string expected) =>
        AssertClosed(() => LinuxSystemdBackend.RequireReplyField(value, expected));

    [Theory]
    [InlineData(":1.0")]
    [InlineData(":1.123456")]
    public void UniqueManagerNameIsAcceptedAsDataOnly(string name) => LinuxSystemdBackend.ValidateManagerName(name);

    [Theory]
    [InlineData("org.freedesktop.systemd1")]
    [InlineData(":1")]
    [InlineData(":1.")]
    [InlineData(":.1")]
    [InlineData(":123")]
    [InlineData(":1..2")]
    [InlineData(":1.canary")]
    [InlineData(":1.2\n")]
    public void InvalidManagerNameHasNoWireValueOrInnerException(string name)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(() => LinuxSystemdBackend.ValidateManagerName(name));
        Assert.Equal("ASEVD410", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("canary", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UniqueManagerNameAcceptsTheMaximumLengthAndRejectsAnExtraCharacter()
    {
        var maximum = ":1." + new string('2', 252);
        LinuxSystemdBackend.ValidateManagerName(maximum);
        AssertClosed(() => LinuxSystemdBackend.ValidateManagerName(maximum + "2"));
    }

    [Theory]
    [InlineData("unit", "job")]
    [InlineData("job", "unit")]
    public void ManagerRepliesRequireTheirSelectedPathPrefixAndSize(string kind, string otherKind)
    {
        var prefix = $"/org/freedesktop/systemd1/{kind}/";
        LinuxSystemdBackend.ValidateManagerObjectPath(prefix + "owner", prefix);
        LinuxSystemdBackend.ValidateManagerObjectPath(prefix + new string('a', 4096 - prefix.Length), prefix);

        AssertClosed(() => LinuxSystemdBackend.ValidateManagerObjectPath($"/org/freedesktop/systemd1/{otherKind}/owner", prefix));
        AssertClosed(() => LinuxSystemdBackend.ValidateManagerObjectPath(prefix + new string('a', 4097 - prefix.Length), prefix));
        AssertClosed(() => LinuxSystemdBackend.ValidateManagerObjectPath(prefix + "canary\n", prefix));
    }

    [Fact]
    public void PropertyNamesRespectBothWireBoundsBeforeADecodedValueIsNeeded()
    {
        LinuxSystemdBackend.ValidatePropertyName("P", 0);
        LinuxSystemdBackend.ValidatePropertyName(new string('a', 128), 511);

        AssertClosed(() => LinuxSystemdBackend.ValidatePropertyName("P", 512));
        AssertClosed(() => LinuxSystemdBackend.ValidatePropertyName("", 0));
        AssertClosed(() => LinuxSystemdBackend.ValidatePropertyName(new string('a', 129), 0));
        AssertClosed(() => LinuxSystemdBackend.ValidatePropertyName("canary\n", 0));
    }

    [Fact]
    public void OutputHandleGuardRequiresTwoOpenValidDescriptors()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), $"appsurface-systemd-output-{Guid.NewGuid():N}");
        const FileShare share = FileShare.ReadWrite | FileShare.Delete;
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, share,
            bufferSize: 4096, FileOptions.DeleteOnClose);
        using var other = File.OpenHandle(path, FileMode.Open, FileAccess.Read, share);
        using var invalid = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
        var original = file.SafeFileHandle;

        LinuxSystemdBackend.RequireOpenOutputHandles(original, other);
        other.Dispose();
        AssertClosed(() => LinuxSystemdBackend.RequireOpenOutputHandles(other, original));
        AssertClosed(() => LinuxSystemdBackend.RequireOpenOutputHandles(original, other));
        AssertClosed(() => LinuxSystemdBackend.RequireOpenOutputHandles(invalid, original));
        AssertClosed(() => LinuxSystemdBackend.RequireOpenOutputHandles(original, invalid));
        Assert.False(original.IsClosed);
    }

    [Fact]
    public void JobAndResultRequireTypedSystemdProperties()
    {
        var (unit, service) = Properties();
        unit["Job"] = VariantValue.Struct(0u, VariantValue.ObjectPath(new ObjectPath("/")));
        service["Result"] = "resources";
        var facts = LinuxUnitProperties.Parse(unit, service);
        Assert.Equal(0u, facts.JobId);
        Assert.Equal("/", facts.JobPath);
        Assert.Equal("resources", facts.Result);

        unit["Job"] = VariantValue.Struct(0u, "/");
        AssertClosed(() => LinuxUnitProperties.Parse(unit, service));
        unit["Job"] = "canary";
        AssertClosed(() => LinuxUnitProperties.Parse(unit, service));
    }

    [Fact]
    public void CollectedCgroupAndZeroPidStayDataWithoutAnExitClaim()
    {
        var (unit, service) = Properties();
        service["ControlGroup"] = string.Empty;
        service["MainPID"] = 0u;
        var result = LinuxUnitProperties.Parse(unit, service);
        Assert.Equal(0u, result.MainPid);
        Assert.Empty(result.ControlGroup);
        Assert.Equal(17, result.ExecMainStatus);
        Assert.Equal(2_000_000ul, result.TimeoutStopMicroseconds);
    }

    [Theory]
    [InlineData("MainPID")]
    [InlineData("ExecMainCode")]
    [InlineData("RemainAfterExit")]
    [InlineData("RuntimeMaxUSec")]
    [InlineData("ControlGroup")]
    public void MissingOrWrongTypedFactsNeverBecomeDefaults(string name)
    {
        var (unit, service) = Properties();
        service.Remove(name);
        AssertClosed(() => LinuxUnitProperties.Parse(unit, service));
        service[name] = name == "ControlGroup" ? (VariantValue)0u : "canary-wire-value";
        AssertClosed(() => LinuxUnitProperties.Parse(unit, service));
    }

    [Theory]
    [InlineData("Id", false)]
    [InlineData("ControlGroup", true)]
    [InlineData("User", true)]
    [InlineData("Group", true)]
    public void PropertyTextIsBoundedAndRejectsControlCharacters(string name, bool isService)
    {
        var (unit, service) = Properties();
        var values = isService ? service : unit;
        values[name] = new string('a', 4096);
        _ = LinuxUnitProperties.Parse(unit, service);
        values[name] = new string('a', 4097);
        AssertClosed(() => LinuxUnitProperties.Parse(unit, service));
        values[name] = "canary\n";
        AssertClosed(() => LinuxUnitProperties.Parse(unit, service));
    }

    [Fact]
    public async Task CancelledOperationIsAbortedButCannotReturnUntilOriginalTaskSettles()
    {
        using var cancellation = new CancellationTokenSource();
        var operation = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = SupervisionOperationJoin.RunAsync(operation.Task, () => aborted.SetResult(), cancellation.Token);
        cancellation.Cancel();
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(joined.IsCompleted);
        operation.SetResult(7); // A late successful reply cannot erase cancellation.
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => joined);
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public async Task OriginalWireFaultRemainsOwnedUntilItIsObserved()
    {
        var failure = new IOException("test operation failure");
        var operation = Task.FromException<int>(failure);
        var abortCalls = 0;
        var error = await Assert.ThrowsAsync<IOException>(() =>
            SupervisionOperationJoin.RunAsync(operation, () => abortCalls++, CancellationToken.None));
        Assert.Same(failure, error);
        Assert.Equal(0, abortCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAnUnauthenticatedConnectionClosesOnSpontaneousCancellation(bool connecting)
    {
        var token = new CancellationToken(true);
        var closes = 0;
        Exception? captured = null;
        var error = await Assert.ThrowsAsync<TaskCanceledException>(() => SupervisionOperationJoin.CallAsync(
            () => SupervisionOperationJoin.RunAsync(Task.FromCanceled<int>(token), () => closes++, default),
            () => closes++, closeOnCancellation: connecting, onFailure: connecting ? null : e => captured = e));

        Assert.Equal(token, error.CancellationToken);
        Assert.Equal(connecting ? 1 : 0, closes);
        Assert.Same(connecting ? null : error, captured);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartConstructionAndJoinedWireFaultsCloseBeforeReturningAFixedFailure(bool start)
    {
        var events = new List<string>();
        var original = new IOException("private-start-canary");
        void Capture(Exception failure)
        {
            Assert.Same(original, failure);
            events.Add("capture");
        }

        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(() => SupervisionOperationJoin.CallAsync(
            () => start ? throw original : Task.FromException<int>(original), () => events.Add("close"),
            onFailure: start ? Capture : null));
        Assert.Equal(start ? new[] { "capture", "close" } : new[] { "close" }, events);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("canary", error.Message);
        Assert.Equal(3, await SupervisionOperationJoin.CallAsync(() => Task.FromResult(3),
            () => Assert.Fail("Unexpected close")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FatalBusFaultSurvivesCloseWithoutBecomingADiagnostic(bool synchronous)
    {
        var original = new OutOfMemoryException();
        var closes = 0;
        Exception? captured = null;
        var error = await Assert.ThrowsAsync<OutOfMemoryException>(() => SupervisionOperationJoin.CallAsync(
            () => synchronous ? throw original : Task.FromException<int>(original),
            () => { closes++; throw new OutOfMemoryException(); }, onFailure: failure => captured = failure));

        Assert.Same(original, error);
        Assert.Null(captured);
        Assert.Equal(1, closes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledConnectionReportsFatalOrSanitizedCloseFailure(bool fatal)
    {
        Exception failure = fatal ? new OutOfMemoryException() : new IOException("private-close-canary");
        var call = SupervisionOperationJoin.CallAsync(
            () => Task.FromCanceled<int>(new CancellationToken(true)), () => throw failure,
            closeOnCancellation: true);

        if (fatal) Assert.Same(failure, await Assert.ThrowsAsync<OutOfMemoryException>(() => call));
        else
        {
            var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(() => call);
            Assert.Equal("ASEVD410", error.Code);
            Assert.Null(error.InnerException);
            Assert.DoesNotContain("canary", error.Message);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationJoinsWireBeforeRethrowingFirstFatalFault(bool fatalAbort)
    {
        var operation = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception abortError = fatalAbort ? new OutOfMemoryException() : new IOException();
        var wireError = new OutOfMemoryException();
        var joined = SupervisionOperationJoin.RunAsync(operation.Task, () => throw abortError,
            new CancellationToken(canceled: true));
        var returnedEarly = joined.IsCompleted;
        operation.SetException(wireError);

        var error = await Assert.ThrowsAsync<OutOfMemoryException>(() => joined.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(returnedEarly);
        Assert.Same(fatalAbort ? abortError : wireError, error);
    }

    [Fact]
    public async Task CancellationAlsoJoinsTheAbortedOperationFault()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var operation = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = SupervisionOperationJoin.RunAsync(operation.Task,
            () => operation.SetException(new IOException("canary-aborted-wire")), cancellation.Token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => joined);
        Assert.True(operation.Task.IsCompleted);
    }

    [Fact]
    public async Task SuccessfulOperationDoesNotAbortItsTransport()
    {
        var abortCalls = 0;
        Assert.Equal(7, await SupervisionOperationJoin.RunAsync(Task.FromResult(7), () => abortCalls++, CancellationToken.None));
        Assert.Equal(0, abortCalls);
    }

    [Fact]
    public async Task AnAbortFailureCannotDetachTheOriginalOperationOrEchoItsException()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var operation = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = SupervisionOperationJoin.RunAsync(operation.Task,
            () => throw new IOException("canary-abort-failure"), cancellation.Token);
        Assert.False(joined.IsCompleted);
        operation.SetResult(1);
        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(() => joined);
        Assert.Equal("ASEVD410", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("canary", error.Message, StringComparison.Ordinal);
    }

    private static void AssertClosed(Action operation)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(operation);
        Assert.Equal("ASEVD410", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("canary", error.Message, StringComparison.Ordinal);
    }

    private static (Dictionary<string, VariantValue> Unit, Dictionary<string, VariantValue> Service) Properties() =>
        (new(StringComparer.Ordinal)
        {
            ["Id"] = "appsurface-evidence-worker-00112233445566778899aabbccddeeff.service",
            ["LoadState"] = "loaded",
            ["ActiveState"] = "inactive",
            ["SubState"] = "dead",
        }, new(StringComparer.Ordinal)
        {
            ["ControlGroup"] = "/system.slice/appsurface-evidence-worker-00112233445566778899aabbccddeeff.service",
            ["MainPID"] = 123u,
            ["ExecMainPID"] = 123u,
            ["ExecMainCode"] = 1,
            ["ExecMainStatus"] = 17,
            ["User"] = "65010",
            ["Group"] = "65011",
            ["Type"] = "exec",
            ["KillMode"] = "control-group",
            ["RemainAfterExit"] = false,
            ["RuntimeMaxUSec"] = 10_000_000ul,
            ["TimeoutStopUSec"] = 2_000_000ul,
        });
    [Fact]
    public void StartErrorMappingUsesOnlyExactClosedNamesWithoutMessages()
    {
        (string Name, LinuxSystemdStartError Category)[] rows =
        [
            ("org.freedesktop.DBus.Error.AccessDenied", LinuxSystemdStartError.AccessDenied),
            ("org.freedesktop.DBus.Error.InvalidArgs", LinuxSystemdStartError.InvalidArgs),
            ("org.freedesktop.DBus.Error.NoReply", LinuxSystemdStartError.NoReply),
            ("org.freedesktop.DBus.Error.ServiceUnknown", LinuxSystemdStartError.ServiceUnknown),
            ("org.freedesktop.DBus.Error.UnknownMethod", LinuxSystemdStartError.UnknownMethod),
            ("org.freedesktop.systemd1.UnitExists", LinuxSystemdStartError.UnitExists),
            ("org.freedesktop.systemd1.LoadFailed", LinuxSystemdStartError.LoadFailed),
            ("org.freedesktop.systemd1.NoSuchUnit", LinuxSystemdStartError.NoSuchUnit),
        ];
        foreach (var row in rows)
        {
            var reply = new DBusErrorReplyException(row.Name, "private-canary-message");
            Assert.Equal(row.Category, LinuxSystemdBackend.ClassifyStartError(reply.ErrorName));
        }
        foreach (var name in new[] { null, "", "private-canary", "org.freedesktop.DBus.Error.AccessDenied\n",
            "org.freedesktop.dbus.Error.AccessDenied", "org.freedesktop.systemd1.NewUnknownError" })
            Assert.Equal(LinuxSystemdStartError.Other, LinuxSystemdBackend.ClassifyStartError(name));
    }

    [Fact]
    public void AnOriginalWireStartFailureSurvivesALaterCancellation()
    {
        LinuxSystemdStartFailure? failure = null;
        var error = new DBusErrorReplyException("org.freedesktop.systemd1.UnitExists", "private-canary");

        LinuxSystemdStartFailure.Capture(ref failure, error);
        var first = Assert.IsType<LinuxSystemdStartFailure>(failure);
        Assert.Equal(LinuxSystemdStartError.UnitExists, first.DBusCategory);

        LinuxSystemdStartFailure.Capture(ref failure, new OperationCanceledException());
        Assert.Same(first, failure);
        Assert.DoesNotContain("canary", first.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AFirstCancellationRecordsItsFamilyWithoutABusErrorCategory()
    {
        LinuxSystemdStartFailure? failure = null;
        LinuxSystemdStartFailure.Capture(ref failure, new OperationCanceledException());

        var first = Assert.IsType<LinuxSystemdStartFailure>(failure);
        Assert.Equal(EvidenceNativeObservationErrorKind.Cancelled, first.ErrorKind);
        Assert.Null(first.DBusCategory);
    }
}
