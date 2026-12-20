using System.Text;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Testing;
using Tmds.DBus.Protocol;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class LinuxOwnerActivationTests
{
    private static readonly Guid Run = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    private const ulong Now = 2_000_000;
    private static void Require(LinuxOwnerFacts value, Guid? runId = null, uint processId = 123) =>
        value.Require(runId ?? Run, processId, "/runtime/dotnet", "/tool/app.dll", "/run/request.json",
            Now, TimeSpan.FromSeconds(30));

    [Fact]
    public void CompleteSampleFitsOriginalDeadlineWithoutIssuingALease()
    {
        var (unit, service) = Properties();
        LinuxSystemdBackend.RequireOwnerWireShape(unit, service);
        var sample = LinuxOwnerFacts.Parse(unit, service);
        Require(sample);
        Assert.Equal(LinuxOwnerFacts.GuardPath(Run), Assert.Single(sample.Conditions).Parameter);
        // Parser copies mutable wire arrays; later source replacement cannot change the sample.
        service["Environment"] = VariantValue.Array(new[] { "canary=secret" });
        Assert.Equal(6, sample.Environment.Count);
        Require(sample);
    }

    [Fact]
    public void OwnerUnitNameDecodesTheGeneratedIdentity() =>
        Assert.Equal(Run, LinuxOwnerFacts.ParseOwnerGeneration(LinuxUnitName.Create(LinuxUnitRole.Owner, Run).Value));

    [Fact]
    public void LiveOwnerSampleRequiresASelectedGenerationAndProcess()
    {
        var sample = Sample();
        AssertClosed(() => Require(sample, runId: Guid.Empty));
        AssertClosed(() => Require(sample, processId: 0));
    }

    [Theory]
    [InlineData("appsurface-evidence-worker-00112233445566778899aabbccddeeff.service")]
    [InlineData("appsurface-evidence-owner-00112233445566778899aabbccddeeff.scope")]
    [InlineData("appsurface-evidence-owner-canary.service")]
    public void OwnerUnitNameRequiresItsRoleSuffixAndGeneration(string unitName) =>
        AssertClosed(() => LinuxOwnerFacts.ParseOwnerGeneration(unitName));

    [Theory]
    [InlineData(0L, 0L, 0ul)]
    [InlineData(2L, 1987L, 2_000_001ul)]
    [InlineData(2L, 999_999_999L, 2_999_999ul)]
    public void MonotonicClockConversionKeepsWholeMicroseconds(long seconds, long nanoseconds, ulong expected) =>
        Assert.Equal(expected, LinuxOwnerActivation.ToMonotonicMicroseconds(0, seconds, nanoseconds));

    [Theory]
    [InlineData(-1, 2L, 0L)]
    [InlineData(0, -1L, 0L)]
    [InlineData(0, 2L, -1L)]
    [InlineData(0, 2L, 1_000_000_000L)]
    public void FailedOrMalformedMonotonicClockSampleRejects(int result, long seconds, long nanoseconds) =>
        AssertClosed(() => LinuxOwnerActivation.ToMonotonicMicroseconds(result, seconds, nanoseconds));

    [Theory]
    [InlineData(2_000_001_987L, 1_000_000_000L, 2_000_001ul)]
    [InlineData(25_999_999L, 10_000_000L, 2_599_999ul)]
    [InlineData(123L, 3L, 41_000_000ul)]
    public void PairedJobTimestampUsesSystemdMicroseconds(long timestamp, long frequency, ulong expected) =>
        Assert.Equal(expected, LinuxOwnerActivation.TimestampMicroseconds(timestamp, frequency));

    [Theory]
    [InlineData(-1L, 1L)]
    [InlineData(1L, 0L)]
    public void InvalidPairedJobTimestampRejects(long timestamp, long frequency) =>
        AssertClosed(() => LinuxOwnerActivation.TimestampMicroseconds(timestamp, frequency));

    [Theory]
    [InlineData("Conditions", false)]
    [InlineData("ConditionResult", false)]
    [InlineData("ActiveEnterTimestampMonotonic", false)]
    [InlineData("Restart", true)]
    [InlineData("FinalKillSignal", true)]
    [InlineData("SendSIGKILL", true)]
    [InlineData("ExecStart", true)]
    [InlineData("EnvironmentFiles", true)]
    [InlineData("Environment", true)]
    [InlineData("UnsetEnvironment", true)]
    [InlineData("PassEnvironment", true)]
    public void MissingAndWrongTypedStartupFactsFailClosed(string key, bool inService)
    {
        var (unit, service) = Properties();
        var source = inService ? service : unit;
        source.Remove(key);
        AssertClosed(() => LinuxOwnerFacts.Parse(unit, service));
        source[key] = "canary-invalid-wire";
        AssertClosed(() => Require(LinuxOwnerFacts.Parse(unit, service)));
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("trigger")]
    [InlineData("negate")]
    [InlineData("path")]
    [InlineData("untested")]
    [InlineData("failed")]
    [InlineData("extra")]
    [InlineData("empty")]
    [InlineData("result")]
    public void ConditionAlternativesCannotReplaceTheSingleSuccessfulPathGuard(string change)
    {
        var facts = Sample();
        var condition = Assert.Single(facts.Conditions);
        var altered = change switch
        {
            "kind" => condition with { Kind = "ConditionFileNotEmpty" },
            "trigger" => condition with { Trigger = true },
            "negate" => condition with { Negate = true },
            "path" => condition with { Parameter = "/run/canary/armed" },
            "untested" => condition with { Result = 0 },
            "failed" => condition with { Result = -1 },
            _ => condition
        };
        facts = facts with
        {
            Conditions = change == "empty" ? [] : change == "extra" ? [condition, condition] : [altered],
            ConditionResult = change != "result"
        };
        AssertClosed(() => Require(facts));
    }

    [Theory]
    [InlineData("Id")]
    [InlineData("LoadState")]
    [InlineData("ActiveState")]
    [InlineData("SubState")]
    [InlineData("MainPID")]
    [InlineData("ExecMainPID")]
    [InlineData("User")]
    [InlineData("Group")]
    [InlineData("Type")]
    [InlineData("KillMode")]
    [InlineData("RemainAfterExit")]
    [InlineData("ControlGroup")]
    public void LiveOwnerShapeRejectsACollectedOrDifferentProcess(string key)
    {
        var (unit, service) = Properties();
        var source = unit.ContainsKey(key) ? unit : service;
        source[key] = key switch
        {
            "MainPID" or "ExecMainPID" => 456u,
            "RemainAfterExit" => true,
            _ => "canary-invalid-owner"
        };
        AssertClosed(() => Require(LinuxOwnerFacts.Parse(unit, service)));
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("kill")]
    [InlineData("signal")]
    [InlineData("ignore")]
    [InlineData("executable")]
    [InlineData("argv")]
    [InlineData("environment")]
    [InlineData("unset")]
    [InlineData("files")]
    [InlineData("pass")]
    public void PolicyMutationCannotBecomeAnArmedOwner(string change)
    {
        var sample = Sample();
        sample = change switch
        {
            "restart" => sample with { Restart = "always" },
            "kill" => sample with { SendSigKill = false },
            "signal" => sample with { FinalKillSignal = 15 },
            "ignore" => sample with { IgnoreFailure = true },
            "executable" => sample with { Executable = "/canary/runtime" },
            "argv" => sample with { Arguments = ["/runtime/dotnet", "/tool/app.dll", "evidence", "supervise", "--request", "/run/canary"] },
            "environment" => sample with { Environment = sample.Environment.Concat(["DOTNET_STARTUP_HOOKS=canary"]).ToArray() },
            "unset" => sample with { UnsetEnvironment = sample.UnsetEnvironment.Skip(1).ToArray() },
            "files" => sample with { EnvironmentFileCount = 1 },
            _ => sample with { PassEnvironmentCount = 1 }
        };
        AssertClosed(() => Require(sample));
    }

    [Theory]
    [InlineData(0ul, 1ul, 25_000_000ul, 5_000_000ul, 30L)]
    [InlineData(2_000_001ul, Now, 25_000_000ul, 5_000_000ul, 30L)]
    [InlineData(1_000_000ul, Now, 0ul, 5_000_000ul, 30L)]
    [InlineData(1_000_000ul, Now, 3_600_000_001ul, 5_000_000ul, 3600L)]
    [InlineData(1_000_000ul, Now, 25_000_000ul, 0ul, 30L)]
    [InlineData(1_000_000ul, Now, 25_000_000ul, 30_000_001ul, 60L)]
    [InlineData(1_000_000ul, 26_000_000ul, 25_000_000ul, 5_000_000ul, 30L)]
    [InlineData(1_000_000ul, Now, 25_000_000ul, 5_000_000ul, 28L)]
    [InlineData(1_000_000ul, Now, 25_000_000ul, 5_000_000ul, 0L)]
    [InlineData(1_000_000ul, Now, 25_000_000ul, 5_000_000ul, 3601L)]
    public void DeadlineCannotBeMissingResetExpiredOrLargerThanTheJob(ulong since, ulong now, ulong runtime, ulong stop, long remaining)
    {
        var facts = Sample();
        facts = facts with
        {
            ActiveSinceMicroseconds = since,
            Unit = facts.Unit with { RuntimeMaxMicroseconds = runtime, TimeoutStopMicroseconds = stop }
        };
        AssertClosed(() => facts.RequireDeadline(now, TimeSpan.FromSeconds(remaining)));
    }

    [Fact]
    public void OwnerRuntimeAndStopLimitsAcceptTheirExactMicrosecondBounds()
    {
        var facts = Sample();
        facts = facts with
        {
            Unit = facts.Unit with { RuntimeMaxMicroseconds = 3_600_000_000, TimeoutStopMicroseconds = 30_000_000 }
        };
        // Thirty seconds of elapsed runtime leave exactly one hour including the stop reserve.
        var now = facts.ActiveSinceMicroseconds + 30_000_000;
        facts.RequireDeadline(now, TimeSpan.FromHours(1));
        AssertClosed(() => facts.RequireDeadline(now - 1, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void StopReserveAndElapsedRuntimeFitExactlyAtTheDeadline()
    {
        Sample().RequireDeadline(Now, TimeSpan.FromSeconds(29));
        AssertClosed(() => Sample().RequireDeadline(Now, TimeSpan.FromSeconds(29) - TimeSpan.FromTicks(10)));
    }

    [Fact]
    public void OriginalStopReserveAllowsCleanupButCannotReopenDispatch()
    {
        var facts = Sample();
        AssertClosed(() => facts.RequireDeadline(26_000_000, TimeSpan.FromSeconds(5)));
        facts.RequireDeadline(26_000_000, TimeSpan.FromSeconds(5), allowStopping: true);
        AssertClosed(() => facts.RequireDeadline(31_000_000, TimeSpan.FromSeconds(5), allowStopping: true));
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("uid")]
    [InlineData("gid")]
    [InlineData("write")]
    [InlineData("read")]
    [InlineData("setid")]
    [InlineData("links")]
    [InlineData("length")]
    [InlineData("inode")]
    public void MarkerMetadataRequiresTheExactRootPrivateOrdinaryObject(string change)
    {
        var value = Marker();
        LinuxOwnerGuard.RequireMarker(value);
        value = change switch
        {
            "kind" => value with { Mode = 0x4180 },
            "uid" => value with { Uid = 123 },
            "gid" => value with { Gid = 123 },
            "write" => value with { Mode = 0x8190 },
            "read" => value with { Mode = 0x8184 },
            "setid" => value with { Mode = 0x8980 },
            "links" => value with { LinkCount = 2 },
            "length" => value with { Length = 32 },
            _ => value with { Inode = 0 }
        };
        AssertClosed(() => LinuxOwnerGuard.RequireMarker(value));
    }

    [Fact]
    public void MarkerParentRequiresTheExactPrivateDirectoryMetadata()
    {
        var parent = Marker() with { Mode = 0x41c0 };
        LinuxOwnerGuard.RequireMarkerParent(parent);

        AssertClosed(() => LinuxOwnerGuard.RequireMarkerParent(parent with { Uid = 123 }));
        AssertClosed(() => LinuxOwnerGuard.RequireMarkerParent(parent with { Gid = 123 }));
        AssertClosed(() => LinuxOwnerGuard.RequireMarkerParent(parent with { Mode = 0x41e8 }));
        AssertClosed(() => LinuxOwnerGuard.RequireMarkerParent(parent with { Inode = 0 }));
    }

    [Fact]
    public void MarkerComparisonUsesTheExactBytesAndOriginalToken()
    {
        var expected = Encoding.ASCII.GetBytes(Run.ToString("N") + "\n");
        using var file = OpenMarkerSample();
        file.Write(expected);
        file.Flush();
        LinuxOwnerGuard.RequireMarkerBytes(file.SafeFileHandle, expected, CancellationToken.None);

        RandomAccess.Write(file.SafeFileHandle, "a"u8, 0);
        AssertClosed(() => LinuxOwnerGuard.RequireMarkerBytes(file.SafeFileHandle, expected, CancellationToken.None));

        var token = new CancellationToken(canceled: true);
        var error = Assert.Throws<OperationCanceledException>(() =>
            LinuxOwnerGuard.RequireMarkerBytes(file.SafeFileHandle, expected, token));
        Assert.Equal(token, error.CancellationToken);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(34)]
    public void MarkerComparisonRejectsTruncationAndTrailingBytes(int length)
    {
        var expected = Encoding.ASCII.GetBytes(Run.ToString("N") + "\n");
        using var file = OpenMarkerSample();
        file.Write(expected);
        file.Flush();
        file.SetLength(length);

        AssertClosed(() => LinuxOwnerGuard.RequireMarkerBytes(file.SafeFileHandle, expected, CancellationToken.None));
    }

    [Fact]
    public void RestoringTheConsumedMarkerCannotReopenTheOwnerAfterARejectedCleanupCheck()
    {
        var guard = new LinuxOwnerActivationFailureGuard();
        var expected = Encoding.ASCII.GetBytes(Run.ToString("N") + "\n");
        using var file = OpenMarkerSample();
        RandomAccess.Write(file.SafeFileHandle, expected, 0);
        guard.RunRecheck(default, duringCleanup: true, CheckMarker);

        // N15: an equally long marker for another generation must poison this activation.
        RandomAccess.Write(file.SafeFileHandle, "ffffffffffffffffffffffffffffffff\n"u8, 0);
        AssertClosed(() => guard.RunRecheck(default, duringCleanup: true, CheckMarker));

        RandomAccess.Write(file.SafeFileHandle, expected, 0);
        CheckMarker();
        AssertClosed(guard.RequireOpenForWork);
        AssertClosed(guard.RequireOpenForCleanup);

        void CheckMarker() => LinuxOwnerGuard.RequireMarkerBytes(file.SafeFileHandle, expected, default);
    }

    [Fact]
    public void RenameMayChangeCtimeButCannotReplaceBytesIdentityOrAccess()
    {
        var before = Marker();
        Assert.True(LinuxOwnerGuard.SameMarkerObject(before, before with { ChangeSeconds = 5 }));
        Assert.True(LinuxOwnerGuard.SameMarkerObject(before, before with { ChangeNanoseconds = 5 }));

        var replacements = new[]
        {
            before with { DeviceMajor = 2 },
            before with { DeviceMinor = 2 },
            before with { Inode = 999 },
            before with { Uid = 123 },
            before with { Gid = 123 },
            before with { Mode = 0x8181 },
            before with { LinkCount = 2 },
            before with { Length = 34 },
            before with { ModifySeconds = 5 },
            before with { ModifyNanoseconds = 5 }
        };
        Assert.All(replacements, after => Assert.False(LinuxOwnerGuard.SameMarkerObject(before, after)));
    }

    [Fact]
    public void RootTeardownAllowanceIncludesCollectionOnlyAfterWorkerReservation()
    {
        Assert.Equal(7, LinuxOwnerActivation.TeardownAllowanceSeconds(7, 13, workerReserved: false));
        Assert.Equal(20, LinuxOwnerActivation.TeardownAllowanceSeconds(7, 13, workerReserved: true));
    }

    [Fact]
    public void OwnerCloseRejectsBothPathsOnceEvenWhenWorkWasAlreadyClosed()
    {
        var guard = new LinuxOwnerActivationFailureGuard();
        guard.RequireOpenForWork();
        guard.CloseWorkAdmission();
        Assert.Throws<EvidenceAdmissionException>(guard.RequireOpenForWork);
        guard.RequireOpenForCleanup();
        Assert.True(guard.TryClose());
        Assert.False(guard.TryClose());
        Assert.Throws<EvidenceAdmissionException>(guard.RequireOpenForWork);
        Assert.Throws<EvidenceAdmissionException>(guard.RequireOpenForCleanup);
    }

    [Fact]
    public void FailedInspectionRejectsCleanupBeforeDisposal()
    {
        var guard = new LinuxOwnerActivationFailureGuard();
        Assert.Throws<IOException>(() => guard.RunRecheck(default, false, () => throw new IOException()));
        Assert.Throws<EvidenceAdmissionException>(guard.RequireOpenForCleanup);
        Assert.True(guard.TryClose());
    }

    [Fact]
    public void ActiveRecheckCancellationClosesAdmissionButKeepsCleanupEligible()
    {
        var guard = new LinuxOwnerActivationFailureGuard();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var error = Assert.Throws<OperationCanceledException>(() => guard.RunRecheck(cancellation.Token,
            duringCleanup: false, () => throw new OperationCanceledException(cancellation.Token)));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.True(guard.AdmissionFailed);
        Assert.False(guard.CleanupRejected);
    }

    [Fact]
    public void SuccessfulRecheckDoesNotChangeFailureLatches()
    {
        var guard = new LinuxOwnerActivationFailureGuard();
        var checkedOwner = false;

        guard.RunRecheck(CancellationToken.None, duringCleanup: false, () => checkedOwner = true);

        Assert.True(checkedOwner);
        Assert.False(guard.AdmissionFailed);
        Assert.False(guard.CleanupRejected);
    }

    [Fact]
    public void CleanupCancellationPreservesTheFailureLatches()
    {
        var guard = new LinuxOwnerActivationFailureGuard();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var error = Assert.Throws<OperationCanceledException>(() => guard.RunRecheck(cancellation.Token,
            duringCleanup: true, () => throw new OperationCanceledException(cancellation.Token)));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.False(guard.AdmissionFailed);
        Assert.False(guard.CleanupRejected);
    }

    [Fact]
    public void NonCancellationRecheckFailureClosesAdmissionAndRejectsCleanupPermanently()
    {
        var guard = new LinuxOwnerActivationFailureGuard();

        Assert.Throws<InvalidOperationException>(() => guard.RunRecheck(CancellationToken.None,
            duringCleanup: false, () => throw new InvalidOperationException("Expected test failure.")));

        Assert.True(guard.AdmissionFailed);
        Assert.True(guard.CleanupRejected);

        guard.CloseWorkAdmission();
        Assert.True(guard.AdmissionFailed);
        Assert.True(guard.CleanupRejected);
    }

    [Fact]
    public void UncanceledOperationCancellationIsARecheckFailure()
    {
        var guard = new LinuxOwnerActivationFailureGuard();

        Assert.Throws<OperationCanceledException>(() => guard.RunRecheck(CancellationToken.None,
            duringCleanup: false, () => throw new OperationCanceledException()));

        Assert.True(guard.AdmissionFailed);
        Assert.True(guard.CleanupRejected);
    }

    [Fact]
    public void MalformedCompoundVariantsDoNotAcceptLeadingValidFields()
    {
        var (unit, service) = Properties();
        var command = service["ExecStart"].GetItem(0);
        service["ExecStart"] = VariantValue.ArrayOfVariant(new[] { command, command });
        AssertClosed(() => LinuxOwnerFacts.Parse(unit, service));
        service["ExecStart"] = VariantValue.ArrayOfVariant(new[] { VariantValue.Struct("/runtime/dotnet") });
        AssertClosed(() => LinuxOwnerFacts.Parse(unit, service));
        (unit, service) = Properties();
        unit["Conditions"] = VariantValue.ArrayOfVariant(new[] { VariantValue.Struct("ConditionPathExists") });
        AssertClosed(() => LinuxOwnerFacts.Parse(unit, service));
    }

    [Theory]
    [InlineData("Conditions", false)]
    [InlineData("ExecStart", true)]
    [InlineData("EnvironmentFiles", true)]
    public void MissingAndWrongCompoundArrayKindsCannotEnterTheNativeOwnerProjection(string key, bool inService)
    {
        var (unit, service) = Properties();
        var properties = inService ? service : unit;
        properties.Remove(key);
        AssertClosed(() => LinuxSystemdBackend.RequireOwnerWireShape(unit, service));

        foreach (var wrong in new[]
        {
            VariantValue.ArrayOfVariant(System.Array.Empty<VariantValue>()),
            (VariantValue)"canary",
            VariantValue.Array(System.Array.Empty<string>())
        })
        {
            properties[key] = wrong;
            AssertClosed(() => LinuxSystemdBackend.RequireOwnerWireShape(unit, service));
        }
    }

    [Fact]
    public void OwnerProjectionRequiresAnExecStartCommandAndStringEnvironmentValues()
    {
        var (unit, service) = Properties();
        var command = service["ExecStart"];
        service["ExecStart"] = new Array<Struct<string, Array<string>, bool, ulong, ulong, ulong, ulong, uint, int, int>>()
            .AsVariantValue();
        LinuxSystemdBackend.RequireOwnerWireShape(unit, service);
        AssertClosed(() => LinuxOwnerFacts.Parse(unit, service));

        service["ExecStart"] = command;
        service["Environment"] = VariantValue.Array(new[] { 0u });
        LinuxSystemdBackend.RequireOwnerWireShape(unit, service);
        AssertClosed(() => LinuxOwnerFacts.Parse(unit, service));
    }

    [Fact]
    public void OwnerProjectionRequiresExactExecStartAndConditionStructFieldCounts()
    {
        var (unit, service) = Properties();
        LinuxSystemdBackend.RequireOwnerWireShape(unit, service);
        Assert.Equal("/usr/bin/env", LinuxOwnerFacts.Parse(unit, service).Executable);
        var exactConditions = unit["Conditions"];

        unit["Conditions"] = new Array<Struct<string, bool, bool, string, int, int>>
        {
            Struct.Create("ConditionPathExists", false, false, LinuxOwnerFacts.GuardPath(Run), 1, 1)
        }.AsVariantValue();
        LinuxSystemdBackend.RequireOwnerWireShape(unit, service);
        AssertClosed(() => LinuxOwnerFacts.Parse(unit, service));

        unit["Conditions"] = exactConditions;
        var arguments = LinuxOwnerFacts.BootstrapArguments("/runtime/dotnet", "/tool/app.dll", "/run/request.json").ToArray();
        service["ExecStart"] = new Array<Struct<string, Array<string>, bool, ulong, ulong, ulong, ulong, uint, int>>
        {
            Struct.Create("/usr/bin/env", new Array<string>(arguments), false, 0ul, 0ul, 0ul, 0ul, 123u, 0)
        }.AsVariantValue();
        LinuxSystemdBackend.RequireOwnerWireShape(unit, service);
        AssertClosed(() => LinuxOwnerFacts.Parse(unit, service));
    }

    [Fact]
    public void OwnerProjectionBoundsSampledTextAndRejectsControlCharacters()
    {
        var (unit, service) = Properties();
        var maximumText = new string('x', 4096);
        service["Restart"] = maximumText;
        Assert.Equal(maximumText, LinuxOwnerFacts.Parse(unit, service).Restart);

        service["Restart"] = maximumText + "canary";
        AssertClosed(() => LinuxOwnerFacts.Parse(unit, service));

        service["Restart"] = "no\ncanary";
        AssertClosed(() => LinuxOwnerFacts.Parse(unit, service));
    }

    [Fact]
    public void BootstrapTupleIsCompleteCopiedReadOnlyDataWithoutNativeAuthority()
    {
        var expected = new[]
        {
            "/usr/bin/env", "-i", "PATH=/usr/bin:/bin", "HOME=/nonexistent", "LANG=C.UTF-8",
            "DOTNET_CLI_TELEMETRY_OPTOUT=1", "DOTNET_CLI_HOME=/tmp", "XDG_RUNTIME_DIR=/tmp", "/runtime/dotnet", "/tool/app.dll",
            "evidence", "supervise", "--request", "/run/request.json"
        };
        var arguments = LinuxOwnerFacts.BootstrapArguments("/runtime/dotnet", "/tool/app.dll", "/run/request.json");
        Assert.Equal(14, arguments.Count);
        Assert.Equal(expected, arguments);
        Assert.Throws<NotSupportedException>(() => { ((IList<string>)arguments)[1] = "canary-option"; });
        var (unit, service) = Properties();
        var wireArguments = expected.ToArray();
        service["ExecStart"] = VariantValue.ArrayOfVariant(new[] { VariantValue.Struct("/usr/bin/env",
            VariantValue.Array(wireArguments), false, 0ul, 0ul, 0ul, 0ul, 123u, 0, 0) });
        var facts = LinuxOwnerFacts.Parse(unit, service);
        wireArguments[1] = "canary-option";
        service["ExecStart"] = VariantValue.ArrayOfVariant(System.Array.Empty<VariantValue>());
        Assert.Equal("/usr/bin/env", facts.Executable);
        Assert.Equal(expected, facts.Arguments);
        Require(facts);
    }

    [Theory]
    [InlineData("/bin/env")]
    [InlineData("/runtime/dotnet")]
    [InlineData("/usr/bin/env-canary")]
    public void AnotherExecutableCannotReplaceTheEnvironmentClearingBootstrap(string executable)
    {
        AssertClosed(() => Require(Sample() with { Executable = executable }));
    }

    [Theory]
    [InlineData("missing-i")]
    [InlineData("wrong-i")]
    [InlineData("extra-argument")]
    [InlineData("extra-assignment")]
    [InlineData("changed-assignment")]
    [InlineData("reordered-assignments")]
    [InlineData("missing-assignment")]
    [InlineData("duplicate-assignment")]
    [InlineData("direct-dotnet")]
    [InlineData("argv-zero")]
    [InlineData("role")]
    public void BootstrapArgumentsRejectMissingOptionsAndCallerAdditions(string change)
    {
        var facts = Sample();
        var arguments = facts.Arguments.ToList();
        switch (change)
        {
            case "missing-i": arguments.RemoveAt(1); break;
            case "wrong-i": arguments[1] = "-u"; break;
            case "extra-argument": arguments.Add("canary-argument"); break;
            case "extra-assignment": arguments.Insert(8, "DOTNET_STARTUP_HOOKS=canary"); break;
            case "changed-assignment": arguments[2] = "PATH=/canary"; break;
            case "reordered-assignments": (arguments[2], arguments[3]) = (arguments[3], arguments[2]); break;
            case "missing-assignment": arguments.RemoveAt(2); break;
            case "duplicate-assignment": arguments[3] = arguments[2]; break;
            case "direct-dotnet": arguments.RemoveRange(0, 8); break;
            case "argv-zero": arguments[0] = "/bin/env"; break;
            case "role": arguments[11] = "worker"; break;
        }
        AssertClosed(() => Require(facts with { Arguments = arguments }));
    }

    [Fact]
    public void WireArgumentBoundRejectsMoreThanTheCompleteBootstrapTuple()
    {
        var (unit, service) = Properties();
        var arguments = Sample().Arguments.Concat(new[] { "canary-argument" }).ToArray();
        service["ExecStart"] = VariantValue.ArrayOfVariant(new[] { VariantValue.Struct("/usr/bin/env",
            VariantValue.Array(arguments), false, 0ul, 0ul, 0ul, 0ul, 123u, 0, 0) });
        AssertClosed(() => LinuxOwnerFacts.Parse(unit, service));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("XDG_RUNTIME_DIR=/canary")]
    [InlineData("XDG_RUNTIME_DIR=relative")]
    [InlineData("XDG_RUNTIME_DIR=/tmp/../canary")]
    public void RuntimeIpcDirectoryMustBeTheFixedLiteralInBothBootstrapViews(string? assignment)
    {
        var valid = Sample();
        Require(valid);
        Assert.Equal("XDG_RUNTIME_DIR=/tmp", valid.Arguments[7]);
        foreach (var argumentsOnly in new[] { true, false })
        {
            var changed = (argumentsOnly ? valid.Arguments : valid.Environment).ToList();
            var index = argumentsOnly ? 7 : 5;
            if (assignment is null) changed.RemoveAt(index);
            else changed[index] = assignment;
            AssertClosed(() => Require(argumentsOnly
                ? valid with { Arguments = changed }
                : valid with { Environment = changed }));
        }
    }

    [Theory]
    [InlineData(8, "/runtime/${canary}/dotnet")]
    [InlineData(8, "/runtime/%n/dotnet")]
    [InlineData(9, "/tool/${canary}/app.dll")]
    [InlineData(9, "/tool/%n/app.dll")]
    [InlineData(13, "/run/${canary}/request.json")]
    [InlineData(13, "/run/%n/request.json")]
    public void MatchingMetadataCannotAuthorizeExpansionSyntaxInAnySuppliedBootstrapPath(int index, string path)
    {
        var facts = Sample();
        var arguments = facts.Arguments.ToArray();
        arguments[index] = path;
        facts = facts with { Arguments = arguments };
        // Expected inputs match argv exactly; rejection must be the path contract, not an argv mismatch.
        AssertClosed(() => facts.Require(Run, 123, arguments[8], arguments[9], arguments[13],
            Now, TimeSpan.FromSeconds(30)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/dotnet")]
    [InlineData("/")]
    [InlineData("/runtime//dotnet")]
    [InlineData("/runtime/../dotnet")]
    [InlineData("/runtime/./dotnet")]
    [InlineData("/runtime\\dotnet")]
    [InlineData("/runtime/canary\ndotnet")]
    public void BootstrapDataRequiresCanonicalAbsolutePaths(string? path)
    {
        AssertClosed(() => LinuxOwnerFacts.BootstrapArguments(path!, "/tool/app.dll", "/run/request.json"));
    }

    [Fact]
    public void ManagedArgumentsEnforceRoleSpecificUtf8PathByteLimits()
    {
        var components = Enumerable.Repeat(new string('é', 127) + "a", 16).ToArray();
        components[0] = new string('é', 127);
        var ownerLimitPath = "/" + string.Join('/', components);
        components[0] += "a";
        var workerLimitPath = "/" + string.Join('/', components);
        var overWorkerLimitPath = ownerLimitPath + "/a";

        Assert.Equal(4095, Encoding.UTF8.GetByteCount(ownerLimitPath));
        Assert.Equal(4096, Encoding.UTF8.GetByteCount(workerLimitPath));
        Assert.Equal(4097, Encoding.UTF8.GetByteCount(overWorkerLimitPath));
        Assert.Equal(14, LinuxOwnerFacts.ManagedArguments(EvidenceProcessRole.Supervisor,
            ownerLimitPath, "/tool/app.dll", "/run/request.json").Count);
        Assert.Equal(14, LinuxOwnerFacts.ManagedArguments(EvidenceProcessRole.Worker,
            workerLimitPath, "/tool/app.dll", "/run/request.json").Count);

        var ownerError = Assert.Throws<EvidenceAdmissionException>(() => LinuxOwnerFacts.ManagedArguments(
            EvidenceProcessRole.Supervisor, workerLimitPath, "/tool/app.dll", "/run/request.json"));
        Assert.Equal("ASEVD402", ownerError.Code);
        var workerError = Assert.Throws<EvidenceAdmissionException>(() => LinuxOwnerFacts.ManagedArguments(
            EvidenceProcessRole.Worker, overWorkerLimitPath, "/tool/app.dll", "/run/request.json"));
        Assert.Equal("ASEVD410", workerError.Code);
    }

    [Fact]
    public void MatchingRuntimeMetadataCannotTurnTheCommandIntoAnEnvironmentAssignment()
    {
        var facts = Sample();
        var arguments = facts.Arguments.ToArray();
        arguments[8] = "/runtime/dot=net";
        facts = facts with { Arguments = arguments };
        AssertClosed(() => facts.Require(Run, 123, arguments[8], arguments[9], arguments[13],
            Now, TimeSpan.FromSeconds(30)));
    }

    [Theory]
    [InlineData("=runtime")]
    [InlineData("/runtime/dot=net")]
    public void BootstrapRuntimeMustBeANonAssignmentCommand(string runtimeHost)
    {
        AssertClosed(() => LinuxOwnerFacts.BootstrapArguments(runtimeHost, "/tool/app.dll", "/run/request.json"));
    }

    [Theory]
    [InlineData("/tool/app=entry.dll", "/run/request.json")]
    [InlineData("/tool/app.dll", "/run/request=data.json")]
    [InlineData("/tool/app=entry.dll", "/run/request=data.json")]
    public void EqualsInPositionalEntryAndRequestPathsDoesNotChangeTheCommandBoundary(string entryPath, string requestPath)
    {
        var facts = Sample();
        var arguments = LinuxOwnerFacts.BootstrapArguments("/runtime/dotnet", entryPath, requestPath);
        Assert.Equal("/runtime/dotnet", arguments[8]);
        Assert.Equal(entryPath, arguments[9]);
        Assert.Equal(requestPath, arguments[13]);
        (facts with { Arguments = arguments }).Require(Run, 123, arguments[8], entryPath, requestPath,
            Now, TimeSpan.FromSeconds(30));
    }

    private static LinuxOwnerFacts Sample() { var (unit, service) = Properties(); return LinuxOwnerFacts.Parse(unit, service); }
    private static LinuxProtectedMetadata Marker() => new(0, 1, 7, 0, 0, 0x8180, 1, 33, 1, 0, 1, 0);

    private static FileStream OpenMarkerSample()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), $"appsurface-marker-sample-{Guid.NewGuid():N}");
        return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 4096,
            FileOptions.DeleteOnClose);
    }

    private static void AssertClosed(Action action)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(action);
        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("canary", error.Message, StringComparison.Ordinal);
    }
    private static (Dictionary<string, VariantValue> Unit, Dictionary<string, VariantValue> Service) Properties()
    {
        var name = LinuxUnitName.Create(LinuxUnitRole.Owner, Run).Value;
        var unit = new Dictionary<string, VariantValue>(StringComparer.Ordinal)
        {
            ["Id"] = name,
            ["LoadState"] = "loaded",
            ["ActiveState"] = "active",
            ["SubState"] = "running",
            ["ActiveEnterTimestampMonotonic"] = 1_000_000ul,
            ["ConditionResult"] = true,
            ["Conditions"] = new Array<Struct<string, bool, bool, string, int>>
            {
                Struct.Create("ConditionPathExists", false, false, LinuxOwnerFacts.GuardPath(Run), 1)
            }.AsVariantValue()
        };
        var argv = new[]
        {
            "/usr/bin/env", "-i", "PATH=/usr/bin:/bin", "HOME=/nonexistent", "LANG=C.UTF-8",
            "DOTNET_CLI_TELEMETRY_OPTOUT=1", "DOTNET_CLI_HOME=/tmp", "XDG_RUNTIME_DIR=/tmp", "/runtime/dotnet", "/tool/app.dll",
            "evidence", "supervise", "--request", "/run/request.json"
        };
        var service = new Dictionary<string, VariantValue>(StringComparer.Ordinal)
        {
            ["ControlGroup"] = "/system.slice/" + name,
            ["MainPID"] = 123u,
            ["ExecMainPID"] = 123u,
            ["ExecMainCode"] = 0,
            ["ExecMainStatus"] = 0,
            ["User"] = "0",
            ["Group"] = "0",
            ["Type"] = "exec",
            ["KillMode"] = "control-group",
            ["RemainAfterExit"] = false,
            ["RuntimeMaxUSec"] = 25_000_000ul,
            ["TimeoutStopUSec"] = 5_000_000ul,
            ["Restart"] = "no",
            ["FinalKillSignal"] = 9,
            ["SendSIGKILL"] = true,
            ["ExecStart"] = new Array<Struct<string, Array<string>, bool, ulong, ulong, ulong, ulong, uint, int, int>>
            {
                Struct.Create("/usr/bin/env", new Array<string>(argv), false, 0ul, 0ul, 0ul, 0ul, 123u, 0, 0)
            }.AsVariantValue(),
            ["Environment"] = VariantValue.Array(LinuxOwnerFacts.FixedEnvironment.ToArray()),
            ["UnsetEnvironment"] = VariantValue.Array(LinuxOwnerFacts.UnsafeEnvironment.ToArray()),
            ["EnvironmentFiles"] = new Array<Struct<string, bool>>().AsVariantValue(),
            ["PassEnvironment"] = VariantValue.Array(System.Array.Empty<string>())
        };
        return (unit, service);
    }
}
