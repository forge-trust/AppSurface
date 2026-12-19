using ForgeTrust.AppSurface.Evidence.Contracts;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Recipe data controls only; these do not dispatch D-Bus calls or establish protected ownership.</summary>
public sealed partial class LinuxWorkerUnitTests
{
    private static readonly TimeSpan TestGuard = TimeSpan.FromSeconds(5);

    [Fact]
    public void FixedArgumentsAndPolicyCannotAddCallerWorkOrWritablePaths()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        Assert.Equal(new[]
        {
            "/usr/bin/env", "-i", "PATH=/usr/bin:/bin", "HOME=/nonexistent", "LANG=C.UTF-8",
            "DOTNET_CLI_TELEMETRY_OPTOUT=1", "DOTNET_CLI_HOME=/tmp", "XDG_RUNTIME_DIR=/tmp", "/usr/share/dotnet/dotnet",
            "/run/tool/appsurface.dll", "evidence", "worker", "--control", "/run/broker/control.sock"
        }, recipe.Arguments);
        var properties = recipe.Properties;
        Assert.Equal(30, properties.Count);
        Assert.Equal("exec", properties["Type"].GetString());
        Assert.Equal("65010", properties["User"].GetString());
        Assert.Equal("65011", properties["Group"].GetString());
        Assert.Empty(properties["SupplementaryGroups"].GetArray<string>());
        Assert.True(properties["NoNewPrivileges"].GetBool());
        Assert.Equal(0UL, properties["CapabilityBoundingSet"].GetUInt64());
        Assert.Equal(0UL, properties["AmbientCapabilities"].GetUInt64());
        Assert.Equal("strict", properties["ProtectSystem"].GetString());
        Assert.Equal("yes", properties["ProtectHome"].GetString());
        Assert.True(properties["PrivateTmp"].GetBool());
        Assert.True(properties["ProtectControlGroups"].GetBool());
        Assert.False(properties["RestrictSUIDSGID"].GetBool());
        Assert.Equal(64UL, properties["TasksMax"].GetUInt64());
        Assert.Equal(1UL << 30, properties["MemoryMax"].GetUInt64());
        Assert.Equal("control-group", properties["KillMode"].GetString());
        Assert.Equal("no", properties["Restart"].GetString());
        Assert.True(properties["RemainAfterExit"].GetBool());
        Assert.True(properties["AddRef"].GetBool());
        Assert.Equal(0UL, properties["LimitCORE"].GetUInt64());
        Assert.Equal("null", properties["StandardInput"].GetString());
        Assert.Equal(new[] { recipe.Owner.Value }, properties["After"].GetArray<string>());
        Assert.Equal(new[] { recipe.Owner.Value }, properties["BindsTo"].GetArray<string>());
        Assert.Equal(new[] { "/run/tool", "/run/subject", "/usr/share/dotnet/dotnet", "/usr/share/dotnet" }, properties["ReadOnlyPaths"].GetArray<string>());
        Assert.Equal(new[] { "/run/output" }, properties["ReadWritePaths"].GetArray<string>());
        Assert.Equal(new[] { "/run/raw-results" }, properties["InaccessiblePaths"].GetArray<string>());
        Assert.Empty(properties["PassEnvironment"].GetArray<string>());
        Assert.Equal(new[]
        {
            "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE", "DOTNET_ROOT",
            "DOTNET_ROOT_X64", "DOTNET_HOST_PATH", "DOTNET_ROLL_FORWARD", "DOTNET_ROLL_FORWARD_TO_PRERELEASE",
            "DOTNET_MULTILEVEL_LOOKUP", "CORECLR_ENABLE_PROFILING", "CORECLR_PROFILER", "CORECLR_PROFILER_PATH",
            "CORECLR_PROFILER_PATH_64", "COR_ENABLE_PROFILING", "COR_PROFILER", "COR_PROFILER_PATH",
            "COMPlus_ReadyToRun", "COMPlus_ZapDisable"
        }, properties["UnsetEnvironment"].GetArray<string>());
        Assert.Equal(new[] { "PATH=/usr/bin:/bin", "HOME=/nonexistent", "LANG=C.UTF-8", "DOTNET_CLI_TELEMETRY_OPTOUT=1", "DOTNET_CLI_HOME=/tmp", "XDG_RUNTIME_DIR=/tmp" }, properties["Environment"].GetArray<string>());
    }

    [Fact]
    public void PropertyAndArgumentViewsCannotMutateTheRecipe()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        recipe.Properties["ReadWritePaths"].GetArray<string>()[0] = "/canary";
        Assert.Equal("/run/output", recipe.Properties["ReadWritePaths"].GetArray<string>()[0]);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)recipe.Arguments)[0] = "/canary");
        Assert.Throws<NotSupportedException>(() =>
            ((IDictionary<string, VariantValue>)recipe.Properties).Add("ExecStartPre", "canary"));
    }

    [Theory]
    [InlineData("/run/canary=runtime/dotnet")]
    [InlineData("/run/canary$runtime/dotnet")]
    [InlineData("/run/canary%runtime/dotnet")]
    [InlineData("/dotnet")]
    public void RuntimeRequiresASafeNonRootParent(string runtimeHost)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        AssertClosed(() => Create(output, error, runtimeHost: runtimeHost));
        _ = Create(output, error);
    }

    [Fact]
    public void PositionalEntryAndSocketAssignmentsStayAfterTheRuntimeCommand()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error, entry: "/run/tool/entry=one.dll", socket: "/run/broker/control=one.sock");
        Assert.Equal(LinuxOwnerFacts.BootstrapArgumentCount, recipe.Arguments.Count);
        Assert.Equal("/usr/share/dotnet/dotnet", recipe.Arguments[8]);
        Assert.Equal("/run/tool/entry=one.dll", recipe.Arguments[9]);
        Assert.Equal("worker", recipe.Arguments[11]);
        Assert.Equal("--control", recipe.Arguments[12]);
        Assert.Equal("/run/broker/control=one.sock", recipe.Arguments[13]);
    }

    [Fact]
    public void SharedBootstrapCannotSelectAnUnknownRole()
    {
        var error = Assert.Throws<EvidenceAdmissionException>(() => LinuxOwnerFacts.ManagedArguments(
            (EvidenceProcessRole)42, "/usr/share/dotnet/dotnet", "/run/tool/appsurface.dll", "/run/broker/control.sock"));
        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("/")]
    [InlineData("/run/../canary")]
    [InlineData("/run/./canary")]
    [InlineData("/run//canary")]
    [InlineData("/run/canary/")]
    [InlineData("/run/canary\n")]
    [InlineData("/run/%n")]
    [InlineData("/run/$HOME")]
    public void UnsafeSocketGrammarHasAClosedFailure(string path)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        AssertClosed(() => Create(output, error, socket: path));
        _ = Create(output, error);
    }

    [Fact]
    public void SocketAndDeploymentLengthsChargeUtf8Bytes()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        _ = Create(output, error, socket: "/" + new string('é', 49) + "a");
        AssertClosed(() => Create(output, error, socket: "/" + new string('é', 50)));
        _ = Create(output, error, entry: "/run/tool/" + new string('a', 4086));
        AssertClosed(() => Create(output, error, entry: "/run/tool/" + new string('a', 4087)));
    }

    [Theory]
    [InlineData(0u, 65011u)]
    [InlineData(65010u, 0u)]
    [InlineData(uint.MaxValue, 65011u)]
    [InlineData(65010u, uint.MaxValue)]
    public void RootOrInvalidAccountNumbersCannotSelectTheWorker(uint uid, uint gid)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        AssertClosed(() => Create(output, error, uid: uid, gid: gid));
        _ = Create(output, error);
    }

    [Fact]
    public void RolesAndRunIdentityMustMatchWithoutCreatingOwnership()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var id = Guid.NewGuid();
        var worker = LinuxUnitName.Create(LinuxUnitRole.Worker, id);
        var owner = LinuxUnitName.Create(LinuxUnitRole.Owner, id);
        AssertClosed(() => Create(output, error, worker: LinuxUnitName.Create(LinuxUnitRole.Producer, id), owner: owner));
        AssertClosed(() => Create(output, error, worker: worker, owner: worker));
        AssertClosed(() => Create(output, error, worker: worker, owner: LinuxUnitName.Create(LinuxUnitRole.Owner, Guid.NewGuid())));
        var recipe = Create(output, error, worker: worker, owner: owner);
        Assert.Same(worker, recipe.Unit);
        Assert.Same(owner, recipe.Owner);
        Assert.StartsWith("appsurface-evidence-worker-", recipe.Unit.Value, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/run/tool")]
    [InlineData("/run/tool/output")]
    [InlineData("/run")]
    [InlineData("/run/subject")]
    [InlineData("/run/raw-results")]
    [InlineData("/usr/share/dotnet/output")]
    [InlineData("/run/broker")]
    public void WritableGrantCannotOverlapProtectedOrDeniedTrees(string outputParent)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        AssertClosed(() => Create(output, error, outputParent: outputParent));
        _ = Create(output, error);
    }

    [Fact]
    public void EntryMustRemainInsideTheSelectedTool()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        AssertClosed(() => Create(output, error, entry: "/run/tool-alias/appsurface.dll"));
        _ = Create(output, error);
    }

    [Fact]
    public void TimeBoundsRoundDownAndNeverRenewTheSuppliedRemainder()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error, allowance: TimeSpan.FromTicks(109), stopping: TimeSpan.FromTicks(19));
        Assert.Equal(9UL, recipe.RuntimeMicroseconds);
        Assert.Equal(1UL, recipe.StoppingMicroseconds);
        Assert.Equal(9UL, recipe.Properties["RuntimeMaxUSec"].GetUInt64());
        Assert.Equal(1UL, recipe.Properties["TimeoutStopUSec"].GetUInt64());
        Assert.True(recipe.RuntimeMicroseconds + recipe.StoppingMicroseconds <= 109UL / 10);
        var seconds = Create(output, error, allowance: TimeSpan.FromSeconds(10), stopping: TimeSpan.FromSeconds(2));
        Assert.Equal(8_000_000UL, seconds.RuntimeMicroseconds);
        Assert.Equal(2_000_000UL, seconds.StoppingMicroseconds);
        foreach (var invalid in new[] { TimeSpan.Zero, TimeSpan.FromTicks(-1), TimeSpan.FromTicks(9) })
        {
            AssertClosed(() => Create(output, error, allowance: invalid));
            AssertClosed(() => Create(output, error, stopping: invalid));
        }
        AssertClosed(() => Create(output, error, allowance: TimeSpan.FromTicks(10), stopping: TimeSpan.FromTicks(11)));
        AssertClosed(() => Create(output, error, allowance: TimeSpan.FromSeconds(2), stopping: TimeSpan.FromSeconds(2)));
        _ = Create(output, error, allowance: TimeSpan.FromHours(1), stopping: TimeSpan.FromSeconds(30));
        AssertClosed(() => Create(output, error, allowance: TimeSpan.FromHours(1) + TimeSpan.FromTicks(1)));
        AssertClosed(() => Create(output, error, allowance: TimeSpan.FromHours(1), stopping: TimeSpan.FromSeconds(30) + TimeSpan.FromTicks(1)));
        AssertClosed(() => Create(output, error, socket: "/run/output/control.sock"));
        AssertClosed(() => Create(output, error, socket: "/run/output/nested/control.sock"));
        AssertClosed(() => Create(output, error, allowance: TimeSpan.FromTicks(19), stopping: TimeSpan.FromTicks(10)));
    }

    [Fact]
    public void InvalidOrClosedHandlesRejectAndValidHandlesStayBorrowed()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        using var invalid = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
        AssertClosed(() => Create(invalid, error));
        AssertClosed(() => Create(output, invalid));
        var recipe = Create(output, error);
        Assert.Same(output, recipe.StandardOutput);
        Assert.Same(error, recipe.StandardError);
        Assert.False(output.IsClosed);
        Assert.False(error.IsClosed);
        using var closedOutput = BorrowedOutput();
        closedOutput.Dispose();
        AssertClosed(() => Create(closedOutput, error));
        error.Dispose();
        AssertClosed(() => Create(output, error));
    }

    [Fact]
    public void MissingHandlesPathsAndMalformedUnicodeHaveOnlyClosedFailures()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        AssertClosed(() => Create(null!, error));
        AssertClosed(() => Create(output, null!));
        AssertClosed(() => Create(output, error, socket: null!));
        AssertClosed(() => Create(output, error, entry: null!));
        AssertClosed(() => Create(output, error, socket: "/run/\ud800"));
        _ = Create(output, error);
    }

    [Fact]
    public void RunningMainRequiresExactLiveStateAndMatchingPositivePids()
    {
        using var output = BorrowedOutput(); using var error = BorrowedError();
        var recipe = Create(output, error); var running = Running(recipe);
        Assert.True(recipe.HasRunningMain(running));
        Assert.False(recipe.HasFinished(running));
        Assert.False(recipe.HasRunningMain(running with { MainPid = 0 }));
        Assert.False(recipe.HasRunningMain(running with { ExecMainPid = 0 }));
        Assert.False(recipe.HasRunningMain(running with { ExecMainPid = running.MainPid + 1 }));
        Assert.False(recipe.HasRunningMain(running with { ActiveState = "activating", SubState = "start" }));
        Assert.False(recipe.HasRunningMain(running with { ActiveState = "inactive", SubState = "dead" }));
        Assert.False(recipe.HasRunningMain(running with { ControlGroup = string.Empty }));
        Assert.False(recipe.HasRunningMain(running with { ExecMainCode = 1 }));
        Assert.False(recipe.HasRunningMain(running with { ExecMainStatus = 1 }));
        Assert.False(output.IsClosed); Assert.False(error.IsClosed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(255)]
    public void TerminalMainRetainsActualExitStatusWithoutClaimingPhysicalSettlement(int status)
    {
        using var output = BorrowedOutput(); using var error = BorrowedError();
        var recipe = Create(output, error);
        var terminal = Running(recipe) with
        {
            MainPid = 0,
            ExecMainCode = 1,
            ExecMainStatus = status,
            ActiveState = status == 0 ? "active" : "failed",
            SubState = status == 0 ? "exited" : "failed"
        };
        Assert.True(recipe.HasFinished(terminal));
        Assert.Equal(status, terminal.ExecMainStatus);
        Assert.False(recipe.HasRunningMain(terminal));
        Assert.True(recipe.HasFinished(terminal with { ControlGroup = string.Empty }));
        Assert.True(recipe.HasFinished(terminal with { ActiveState = "inactive", SubState = "dead" }));
        Assert.False(output.IsClosed); Assert.False(error.IsClosed);
    }

    [Fact]
    public void UninitializedLiveAndSignalExitSamplesCannotMatchNormalTerminalMain()
    {
        using var output = BorrowedOutput(); using var error = BorrowedError();
        var recipe = Create(output, error);
        var pending = Running(recipe) with
        {
            ActiveState = "inactive",
            SubState = "dead",
            ControlGroup = string.Empty,
            MainPid = 0,
            ExecMainPid = 0,
            ExecMainCode = 0,
            ExecMainStatus = 0
        };
        Assert.False(recipe.HasFinished(pending));
        Assert.False(recipe.HasRunningMain(pending));
        Assert.False(recipe.HasFinished(pending with { ExecMainPid = 4001 }));
        Assert.False(recipe.HasFinished(pending with { ExecMainCode = 1 }));
        var terminal = pending with { ExecMainPid = 4001, ExecMainCode = 1 };
        Assert.True(recipe.HasFinished(terminal));
        Assert.False(recipe.HasFinished(terminal with { MainPid = 4001 }));
        Assert.False(recipe.HasFinished(terminal with { ExecMainCode = 2, ExecMainStatus = 9 }));
        Assert.False(recipe.HasFinished(terminal with { ActiveState = "deactivating", SubState = "stop" }));
        Assert.False(recipe.HasFinished(terminal with { ActiveState = "active", SubState = "running" }));
        Assert.False(recipe.HasFinished(terminal with { ActiveState = "failed", SubState = "dead" }));
        Assert.False(recipe.HasFinished(terminal with { ActiveState = "inactive", SubState = "failed" }));
    }

    [Theory]
    [InlineData("id")]
    [InlineData("load")]
    [InlineData("uid")]
    [InlineData("gid")]
    [InlineData("type")]
    [InlineData("kill")]
    [InlineData("remain")]
    [InlineData("runtime")]
    [InlineData("stop")]
    [InlineData("cgroup")]
    [InlineData("cgroup-prefix")]
    [InlineData("null-cgroup")]
    public void SampledUnitAndPolicyMismatchRejectBothPredicates(string field)
    {
        using var output = BorrowedOutput(); using var error = BorrowedError();
        var recipe = Create(output, error); var valid = Running(recipe);
        var bad = field switch
        {
            "id" => valid with { Id = recipe.Owner.Value },
            "load" => valid with { LoadState = "not-found" },
            "uid" => valid with { User = "0" },
            "gid" => valid with { Group = "065011" },
            "type" => valid with { Type = "simple" },
            "kill" => valid with { KillMode = "process" },
            "remain" => valid with { RemainAfterExit = false },
            "runtime" => valid with { RuntimeMaxMicroseconds = recipe.RuntimeMicroseconds + 1 },
            "stop" => valid with { TimeoutStopMicroseconds = recipe.StoppingMicroseconds + 1 },
            "cgroup" => valid with { ControlGroup = "/system.slice/" + recipe.Owner.Value },
            "cgroup-prefix" => valid with { ControlGroup = valid.ControlGroup + "/child" },
            "null-cgroup" => valid with { ControlGroup = null! },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        AssertClosed(() => recipe.HasRunningMain(bad));
        AssertClosed(() => recipe.HasFinished(bad));
        Assert.True(recipe.HasRunningMain(valid));
    }

    [Theory]
    [InlineData("main-pid")]
    [InlineData("exec-pid")]
    [InlineData("negative-status")]
    [InlineData("oversize-exit-byte")]
    public void ImpossiblePidOrNormalExitStatusDataHasOnlyClosedFailure(string field)
    {
        using var output = BorrowedOutput(); using var error = BorrowedError();
        var recipe = Create(output, error);
        var valid = Running(recipe) with { MainPid = 0, ExecMainCode = 1, ActiveState = "active", SubState = "exited" };
        var bad = field switch
        {
            "main-pid" => valid with { MainPid = uint.MaxValue },
            "exec-pid" => valid with { ExecMainPid = uint.MaxValue },
            "negative-status" => valid with { ExecMainStatus = -1 },
            "oversize-exit-byte" => valid with { ExecMainStatus = 256 },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        AssertClosed(() => recipe.HasRunningMain(bad));
        AssertClosed(() => recipe.HasFinished(bad));
        AssertClosed(() => recipe.HasRunningMain(null!));
        AssertClosed(() => recipe.HasFinished(null!));
        Assert.True(recipe.HasFinished(valid));
    }

    [Theory]
    [InlineData("inactive", "dead", 1, 0)]
    [InlineData("failed", "failed", 1, 255)]
    [InlineData("inactive", "dead", 2, 1)]
    [InlineData("failed", "failed", 2, 64)]
    [InlineData("inactive", "dead", 3, 1)]
    [InlineData("failed", "failed", 3, 64)]
    public void StoppedMetadataRequiresClosedStateAndRealTerminationRecord(string state, string substate,
        int code, int status)
    {
        using var output = BorrowedOutput(); using var error = BorrowedError();
        var recipe = Create(output, error);
        var stopped = Running(recipe) with
        {
            ActiveState = state,
            SubState = substate,
            MainPid = 0,
            ExecMainCode = code,
            ExecMainStatus = status
        };
        Assert.True(recipe.HasStopped(stopped));
        Assert.True(recipe.HasStopped(stopped with { ControlGroup = string.Empty }));
        Assert.Equal(code == 1, recipe.HasFinished(stopped));
        Assert.False(recipe.HasRunningMain(stopped));
        Assert.False(recipe.HasStopped(stopped with { ActiveState = "active", SubState = "exited" }));
        Assert.False(recipe.HasStopped(stopped with { ActiveState = "inactive", SubState = "failed" }));
        Assert.False(recipe.HasStopped(stopped with { ActiveState = "failed", SubState = "dead" }));
        Assert.False(recipe.HasStopped(stopped with { MainPid = stopped.ExecMainPid }));
        Assert.False(recipe.HasStopped(stopped with { ExecMainPid = 0 }));
        Assert.False(recipe.HasStopped(stopped with { ExecMainPid = 0, ExecMainCode = 0, ExecMainStatus = 0 }));
        Assert.False(recipe.HasStopped(stopped with { ExecMainCode = 0, ExecMainStatus = 0 }));
        Assert.False(recipe.HasStopped(stopped with { ExecMainCode = 4 }));
        foreach (var bad in new[]
        {
            stopped with { Id = recipe.Owner.Value }, stopped with { LoadState = "not-found" },
            stopped with { User = "0" }, stopped with { Group = "0" }, stopped with { Type = "simple" },
            stopped with { KillMode = "process" }, stopped with { RemainAfterExit = false },
            stopped with { RuntimeMaxMicroseconds = recipe.RuntimeMicroseconds + 1 },
            stopped with { TimeoutStopMicroseconds = recipe.StoppingMicroseconds + 1 },
            stopped with { ControlGroup = "/system.slice/" + recipe.Owner.Value },
            stopped with { ExecMainCode = 1, ExecMainStatus = 256 },
            stopped with { ExecMainCode = 2, ExecMainStatus = 0 },
            stopped with { ExecMainCode = 3, ExecMainStatus = 65 }
        }) AssertClosed(() => recipe.HasStopped(bad));
        AssertClosed(() => recipe.HasStopped(null!));
        Assert.False(output.IsClosed); Assert.False(error.IsClosed);
    }

    /// <summary>Detached terminal records classify as terminal without capturing a kernel identity or accepting an exit.</summary>
    [Theory]
    [InlineData("failed", "failed", 3, 6)]
    [InlineData("failed", "failed", 2, 9)]
    [InlineData("failed", "failed", 1, 0)]
    [InlineData("failed", "failed", 1, 1)]
    [InlineData("active", "exited", 1, 0)]
    [InlineData("active", "exited", 2, 9)]
    [InlineData("active", "exited", 3, 6)]
    [InlineData("inactive", "dead", 1, 1)]
    public void StartupClassifierRecognizesRecordedTerminalWithoutAcceptingTheExit(string state, string substate,
        int code, int status)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var terminal = Running(recipe) with
        {
            ActiveState = state,
            SubState = substate,
            MainPid = 0,
            ExecMainCode = code,
            ExecMainStatus = status,
        };

        Assert.Equal(LinuxWorkerStartupState.Terminal, recipe.ClassifyStartup(terminal));
        Assert.Equal(LinuxWorkerStartupState.Terminal,
            recipe.ClassifyStartup(terminal with { ControlGroup = string.Empty }));
        Assert.Equal(code, terminal.ExecMainCode);
        Assert.Equal(status, terminal.ExecMainStatus);
        if (state == "active" && substate == "exited" && code is 2 or 3)
            Assert.False(recipe.HasStopped(terminal));
        Assert.False(output.IsClosed);
        Assert.False(error.IsClosed);
    }

    /// <summary>Uninitialized dead metadata cannot be mistaken for an execution that actually terminated.</summary>
    [Fact]
    public void StartupClassifierKeepsUninitializedDeadMetadataPending()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var pending = Running(recipe) with
        {
            ActiveState = "inactive",
            SubState = "dead",
            ControlGroup = string.Empty,
            MainPid = 0,
            ExecMainPid = 0,
            ExecMainCode = 0,
            ExecMainStatus = 0,
        };

        Assert.Equal(LinuxWorkerStartupState.Pending, recipe.ClassifyStartup(pending));
        Assert.Equal(LinuxWorkerStartupState.Pending,
            recipe.ClassifyStartup(pending with { ExecMainPid = 4001 }));
        Assert.Equal(LinuxWorkerStartupState.Terminal,
            recipe.ClassifyStartup(pending with { ExecMainPid = 4001, ExecMainCode = 1 }));
        Assert.Equal(LinuxWorkerStartupState.Pending,
            recipe.ClassifyStartup(pending with { ActiveState = "active", SubState = "exited", ExecMainPid = 4001 }));
    }

    /// <summary>The valid running neighbor reaches kernel capture; a mixed zero-main sample continues waiting.</summary>
    [Fact]
    public void StartupClassifierDistinguishesRunningMainFromMixedZeroMainMetadata()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var running = Running(recipe);

        Assert.Equal(LinuxWorkerStartupState.Running, recipe.ClassifyStartup(running));
        Assert.Equal(LinuxWorkerStartupState.Pending, recipe.ClassifyStartup(running with { MainPid = 0 }));
        Assert.Equal(LinuxWorkerStartupState.Pending,
            recipe.ClassifyStartup(running with { ActiveState = "activating", SubState = "start" }));
        Assert.Equal(LinuxWorkerStartupState.Running, recipe.ClassifyStartup(running));
    }

    [Fact]
    public async Task StartupWaitChecksOutputBetweenPendingAndRunningSamples()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        using var startup = new CancellationTokenSource();
        var recipe = Create(output, error);
        var running = Running(recipe);
        var samples = new Queue<LinuxUnitProperties>([running with { MainPid = 0 }, running]);
        var calls = new List<string>();

        var result = await LinuxWorkerProcess.WaitForRunningMainAsync(recipe, token =>
        {
            Assert.Equal(startup.Token, token);
            calls.Add("read");
            return Task.FromResult(samples.Dequeue());
        }, () => calls.Add("output"), startup.Token).WaitAsync(TestGuard);

        Assert.Same(running, result);
        Assert.Equal(["read", "output", "read"], calls);
        Assert.Empty(samples);
    }

    [Fact]
    public async Task StartupWaitRejectsAnAlreadyExitedWorkerBeforeCheckingPendingOutput()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var terminal = Exited(Running(recipe), status: 0);

        var rejected = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            LinuxWorkerProcess.WaitForRunningMainAsync(recipe, _ => Task.FromResult(terminal),
                () => Assert.Fail("A terminal sample must reject before checking pending output."), default));

        Assert.Equal("ASEVD410", rejected.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingStartupFailureOrCancellationPreventsAnotherRead(bool cancel)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        using var startup = new CancellationTokenSource();
        var recipe = Create(output, error);
        var pending = Running(recipe) with { MainPid = 0 };
        var outputFailure = new IOException("the original output failed");
        var reads = 0;
        var operation = LinuxWorkerProcess.WaitForRunningMainAsync(recipe, token =>
        {
            Assert.Equal(startup.Token, token);
            Assert.Equal(1, ++reads);
            return Task.FromResult(pending);
        }, () =>
        {
            if (!cancel) throw outputFailure;
            startup.Cancel();
        }, startup.Token);

        if (cancel)
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            Assert.Equal(startup.Token, cancelled.CancellationToken);
        }
        else Assert.Same(outputFailure, await Assert.ThrowsAsync<IOException>(() => operation));
    }

    [Fact]
    public async Task MonitorWaitReturnsTheOriginalMainProcessNonzeroExit()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        using var monitor = new CancellationTokenSource();
        var recipe = Create(output, error);
        var running = Running(recipe);
        var terminal = Exited(running, status: 17);
        var samples = new Queue<LinuxUnitProperties>([running, terminal]);

        var result = await LinuxWorkerProcess.WaitForNaturalTerminalAsync(recipe, running.MainPid, token =>
        {
            Assert.Equal(monitor.Token, token);
            return Task.FromResult(samples.Dequeue());
        }, monitor.Token).WaitAsync(TestGuard);

        Assert.Same(terminal, result);
        Assert.Equal(17, result.ExecMainStatus);
        Assert.Empty(samples);
    }

    [Fact]
    public async Task MonitorWaitRetriesMixedZeroMainNormalExitBeforeAcceptingConsistentTerminalSample()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        using var monitor = new CancellationTokenSource();
        var recipe = Create(output, error);
        var running = Running(recipe);
        var mixed = running with { MainPid = 0, ExecMainCode = 1, ExecMainStatus = 0 };
        var terminal = Exited(running, status: 0);
        var samples = new Queue<LinuxUnitProperties>([mixed, terminal]);
        var reads = 0;

        var result = await LinuxWorkerProcess.WaitForNaturalTerminalAsync(recipe, running.MainPid, token =>
        {
            Assert.Equal(monitor.Token, token);
            reads++;
            return Task.FromResult(samples.Dequeue());
        }, monitor.Token).WaitAsync(TestGuard);

        Assert.Same(terminal, result);
        Assert.Equal(2, reads);
        Assert.Empty(samples);
    }

    [Theory]
    [InlineData("running-replacement")]
    [InlineData("terminal-replacement")]
    [InlineData("mixed-zero-main-replacement")]
    [InlineData("signal-exit")]
    public async Task MonitorWaitRejectsSamplesThatCannotBelongToTheOriginalNaturalExit(string mismatch)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var running = Running(recipe);
        var terminal = Exited(running, status: 0);
        var sample = mismatch switch
        {
            "running-replacement" => running with { MainPid = running.MainPid + 1, ExecMainPid = running.MainPid + 1 },
            "terminal-replacement" => terminal with { ExecMainPid = terminal.ExecMainPid + 1 },
            "mixed-zero-main-replacement" => running with { MainPid = 0, ExecMainCode = 1, ExecMainPid = running.ExecMainPid + 1 },
            "signal-exit" => terminal with { ActiveState = "failed", SubState = "failed", ExecMainCode = 2, ExecMainStatus = 9 },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch)),
        };
        var reads = 0;

        var rejected = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            LinuxWorkerProcess.WaitForNaturalTerminalAsync(recipe, running.MainPid, _ =>
            {
                Assert.Equal(1, ++reads);
                return Task.FromResult(sample);
            }, default));

        Assert.Equal("ASEVD410", rejected.Code);
    }

    [Fact]
    public async Task MonitorWaitCancellationWhileRunningPreventsAnotherRead()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        using var monitor = new CancellationTokenSource();
        var recipe = Create(output, error);
        var running = Running(recipe);
        var reads = 0;

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LinuxWorkerProcess.WaitForNaturalTerminalAsync(recipe, running.MainPid, token =>
            {
                Assert.Equal(1, ++reads);
                Assert.Equal(monitor.Token, token);
                monitor.Cancel();
                return Task.FromResult(running);
            }, monitor.Token));

        Assert.Equal(monitor.Token, cancelled.CancellationToken);
    }

    [Fact]
    public async Task SettlementWaitRequiresTheOriginalStoppedMainBeforeInspectingItsGroup()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        using var cleanup = new CancellationTokenSource();
        var recipe = Create(output, error);
        var running = Running(recipe);
        var stopped = Stopped(running);
        var samples = new Queue<LinuxUnitProperties>(
            [running, stopped with { ExecMainPid = stopped.ExecMainPid + 1 }, stopped, stopped, stopped]);
        var empty = new LinuxCgroupSample(true, false, false, 0, 28, 100);
        var groups = new Queue<LinuxCgroupSample>([empty with { Populated = true }, empty with { Frozen = true }, empty]);
        var calls = new List<string>();

        await LinuxWorkerProcess.WaitForStoppedUnitAndGroupAsync(recipe, running.MainPid, token =>
        {
            Assert.Equal(cleanup.Token, token);
            calls.Add("unit");
            return Task.FromResult(samples.Dequeue());
        }, token =>
        {
            Assert.Equal(cleanup.Token, token);
            calls.Add("group");
            return groups.Dequeue();
        }, cleanup.Token).WaitAsync(TestGuard);

        Assert.Equal(["unit", "unit", "unit", "group", "unit", "group", "unit", "group"], calls);
        Assert.Empty(samples);
        Assert.Empty(groups);
    }

    /// <summary>Each mismatch changes one part of a previously accepted systemd recovery response.</summary>
    public enum RecoveryMismatch
    {
        WrongUnit,
        WrongOwner,
        ExtraOwner,
        DuplicateOwner,
        EmptyOwners,
        ScalarOwner,
        NumericOwners,
        MissingBindsTo,
        WrongExecutable,
        IgnoreFailure,
        ChangedArgument,
        ExtraArgument,
        MalformedExecStart
    }

    /// <summary>Run each mismatch as an independent, named test case.</summary>
    public static TheoryData<RecoveryMismatch> RecoveryMismatches => new(Enum.GetValues<RecoveryMismatch>());

    [Theory]
    [MemberData(nameof(RecoveryMismatches))]
    public void RecoveryRequiresTheOriginalUnitOwnerAndCompleteCommand(RecoveryMismatch mutation)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var unit = new Dictionary<string, VariantValue>
        {
            ["Id"] = recipe.Unit.Value,
            ["BindsTo"] = recipe.Properties["BindsTo"]
        };
        var service = new Dictionary<string, VariantValue> { ["ExecStart"] = Commands() };
        LinuxSystemdBackend.RequireRecoveryIdentity(recipe, unit, service);
        switch (mutation)
        {
            case RecoveryMismatch.WrongUnit: unit["Id"] = "canary"; break;
            case RecoveryMismatch.WrongOwner: unit["BindsTo"] = VariantValue.Array(new[] { "canary" }); break;
            case RecoveryMismatch.ExtraOwner:
                unit["BindsTo"] = VariantValue.Array(new[] { recipe.Owner.Value, "canary" });
                break;
            case RecoveryMismatch.DuplicateOwner:
                unit["BindsTo"] = VariantValue.Array(new[] { recipe.Owner.Value, recipe.Owner.Value });
                break;
            case RecoveryMismatch.EmptyOwners:
                unit["BindsTo"] = VariantValue.Array(System.Array.Empty<string>());
                break;
            case RecoveryMismatch.ScalarOwner: unit["BindsTo"] = recipe.Owner.Value; break;
            case RecoveryMismatch.NumericOwners: unit["BindsTo"] = VariantValue.Array(new uint[] { 1 }); break;
            case RecoveryMismatch.MissingBindsTo: unit.Remove("BindsTo"); break;
            case RecoveryMismatch.WrongExecutable: service["ExecStart"] = Commands("canary"); break;
            case RecoveryMismatch.IgnoreFailure: service["ExecStart"] = Commands(ignoreFailure: true); break;
            case RecoveryMismatch.ChangedArgument:
                var changed = recipe.Arguments.ToArray();
                changed[^1] = "canary";
                service["ExecStart"] = Commands(arguments: changed);
                break;
            case RecoveryMismatch.ExtraArgument:
                service["ExecStart"] = Commands(arguments: [.. recipe.Arguments, "canary"]);
                break;
            case RecoveryMismatch.MalformedExecStart: service["ExecStart"] = "canary"; break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        AssertClosed(() => LinuxSystemdBackend.RequireRecoveryIdentity(recipe, unit, service));

        VariantValue Commands(string? executable = null, bool ignoreFailure = false,
            IReadOnlyList<string>? arguments = null) =>
            new Array<Struct<string, Array<string>, bool, ulong, ulong, ulong, ulong, uint, int, int>>
            {
                Struct.Create(executable ?? recipe.Arguments[0], new Array<string>(arguments ?? recipe.Arguments),
                    ignoreFailure, 0ul, 0ul, 0ul, 0ul, 123u, 0, 0)
            }.AsVariantValue();
    }

    [Fact]
    public async Task FailedStartRequiresBothSuccessfulStopsBeforeWorkerSettlement()
    {
        foreach (var failStop in new[] { false, true })
        {
            var pending = new SupervisionPendingStart(LinuxUnitName.Create(LinuxUnitRole.Worker, Guid.NewGuid()));
            await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
                pending.StartAsync(_ => Task.FromException<string>(new IOException()), default));
            var successfulStops = 0;
            await Assert.ThrowsAsync<EvidenceAdmissionException>(() => pending.StopAsync(_ =>
            {
                if (failStop) return Task.FromException(new IOException());
                successfulStops++;
                return Task.CompletedTask;
            }, default));

            Assert.True(pending.Snapshot.ReservedStartAndStopJoined);
            Assert.Equal(!failStop, LinuxWorkerProcess.HasJoinedWorkerProcedures(pending.Snapshot, successfulStops, false));
            Assert.False(LinuxWorkerProcess.HasJoinedWorkerProcedures(pending.Snapshot, successfulStops, true));
        }
    }

    [Fact]
    public async Task PreSpawnFailureRequiresSettledJobsAndAnEmptyGroup()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var stopped = Stopped(Running(recipe));
        var failed = stopped with
        {
            ActiveState = "failed",
            SubState = "failed",
            MainPid = 0,
            ExecMainPid = 0,
            ExecMainCode = 0,
            ExecMainStatus = 0,
            Result = "resources",
            JobId = 0,
            JobPath = "/"
        };
        Assert.True(recipe.HasPreSpawnFailure(failed));
        Assert.False(recipe.HasStopped(failed));
        Assert.False(recipe.HasPreSpawnFailure(failed with { Result = "success" }));
        Assert.False(recipe.HasPreSpawnFailure(failed with { JobId = 42, JobPath = "/org/freedesktop/systemd1/job/42" }));
        Assert.False(recipe.HasPreSpawnFailure(failed with { JobId = null, JobPath = null }));
        Assert.False(recipe.HasPreSpawnFailure(failed with { ExecMainPid = 42 }));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var probes = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LinuxWorkerProcess.WaitForStoppedUnitAndGroupAsync(recipe, null, _ => Task.FromResult(failed),
                _ => { probes++; return new(false, null, null, null, null, null); }, cancelled.Token));
        Assert.Equal(0, probes);

        await LinuxWorkerProcess.WaitForStoppedUnitAndGroupAsync(recipe, null, _ => Task.FromResult(failed),
            _ => { probes++; return new(false, null, null, null, null, null); }, default,
            allowPreSpawnFailure: true).WaitAsync(TestGuard);
        Assert.Equal(1, probes);
    }

    [Fact]
    public async Task SettlementWaitAllowsAnAbsentGroupAfterAStopWithoutCapturedMain()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var stopped = Stopped(Running(recipe));
        var reads = 0;

        await LinuxWorkerProcess.WaitForStoppedUnitAndGroupAsync(recipe, null, _ =>
        {
            Assert.Equal(1, ++reads);
            return Task.FromResult(stopped);
        }, _ => new LinuxCgroupSample(false, null, null, null, null, null), default).WaitAsync(TestGuard);

        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task SettlementWaitRejectsIncompleteGroupDataInsteadOfAssumingItIsEmpty()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var stopped = Stopped(Running(recipe));

        var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            LinuxWorkerProcess.WaitForStoppedUnitAndGroupAsync(recipe, stopped.ExecMainPid, _ => Task.FromResult(stopped),
                _ => new LinuxCgroupSample(true, false, false, 0, 28, null), default).WaitAsync(TestGuard));

        Assert.Equal("ASEVD410", failure.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedMainPermitsTheFirstGroupProbeOnlyWhileCleanupIsLive(bool cancelDuringRead)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        using var cleanup = new CancellationTokenSource();
        var recipe = Create(output, error);
        var workerPid = Running(recipe).MainPid;
        var stopped = StoppedWithNoPendingJob(recipe);
        var reads = 0;
        var probes = 0;

        // The live case must reach the group check with the same sample, without a polling retry.
        var settlement = LinuxWorkerProcess.WaitForStoppedUnitAndGroupAsync(recipe, workerPid, token =>
        {
            Assert.Equal(1, ++reads);
            Assert.Equal(cleanup.Token, token);
            if (cancelDuringRead) cleanup.Cancel();
            return Task.FromResult(stopped);
        }, token =>
        {
            probes++;
            Assert.Equal(cleanup.Token, token);
            return new LinuxCgroupSample(true, false, false, 0, 28, 100);
        }, cleanup.Token);

        if (cancelDuringRead)
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => settlement.WaitAsync(TestGuard));
            Assert.Equal(cleanup.Token, cancelled.CancellationToken);
        }
        else
        {
            await settlement.WaitAsync(TestGuard);
        }
        Assert.Equal(1, reads);
        Assert.Equal(cancelDuringRead ? 0 : 1, probes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationDuringTheGroupProbePreventsSettlementAndFurtherReads(bool populated)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        using var cleanup = new CancellationTokenSource();
        var recipe = Create(output, error);
        var stopped = Stopped(Running(recipe));
        var reads = 0;

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LinuxWorkerProcess.WaitForStoppedUnitAndGroupAsync(recipe, stopped.ExecMainPid, _ =>
            {
                Assert.Equal(1, ++reads);
                return Task.FromResult(stopped);
            }, token =>
            {
                Assert.Equal(cleanup.Token, token);
                cleanup.Cancel();
                // Even an empty group cannot authorize settlement after cancellation.
                return new LinuxCgroupSample(true, populated, false, 0, 28, 100);
            }, cleanup.Token).WaitAsync(TestGuard));

        Assert.Equal(cleanup.Token, cancelled.CancellationToken);
    }

    /// <summary>Invalid signal endpoints retain the fixed rejection beside a valid terminal signal.</summary>
    [Theory]
    [InlineData(2, 0)]
    [InlineData(2, 65)]
    [InlineData(3, 0)]
    [InlineData(3, 65)]
    public void StartupClassifierRejectsInvalidSignalStatusWithTheOriginalDiagnostic(int code, int signal)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var valid = Running(recipe) with
        {
            ActiveState = "failed",
            SubState = "failed",
            MainPid = 0,
            ExecMainCode = code,
            ExecMainStatus = 6,
        };
        Assert.Equal(LinuxWorkerStartupState.Terminal, recipe.ClassifyStartup(valid));

        AssertStartupRejected(() => { recipe.ClassifyStartup(valid with { ExecMainStatus = signal }); });
    }

    /// <summary>Composing startup predicates preserves exact unit and recipe policy rejection.</summary>
    [Theory]
    [InlineData("id")]
    [InlineData("uid")]
    [InlineData("gid")]
    [InlineData("type")]
    [InlineData("runtime")]
    [InlineData("cgroup")]
    [InlineData("null")]
    public void StartupClassifierRejectsForeignUnitOrPolicyWithoutAnInnerException(string field)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var valid = Running(recipe);
        Assert.Equal(LinuxWorkerStartupState.Running, recipe.ClassifyStartup(valid));
        var bad = field switch
        {
            "id" => valid with { Id = recipe.Owner.Value },
            "uid" => valid with { User = "0" },
            "gid" => valid with { Group = "0" },
            "type" => valid with { Type = "simple" },
            "runtime" => valid with { RuntimeMaxMicroseconds = recipe.RuntimeMicroseconds + 1 },
            "cgroup" => valid with { ControlGroup = "/system.slice/" + recipe.Owner.Value },
            "null" => null!,
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        AssertStartupRejected(() => { recipe.ClassifyStartup(bad); });
        Assert.Equal(LinuxWorkerStartupState.Running, recipe.ClassifyStartup(valid));
    }

    private static void AssertStartupRejected(Action action)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(action);
        Assert.Equal("ASEVD410", error.Code);
        Assert.Equal("ASEVD410: The protected systemd operation or its response is invalid."
            + " Fix: use an explicit mode and supported protected worker. See start-here/evidencehost.md.", error.Message);
        Assert.Null(error.InnerException);
    }

    private static LinuxUnitProperties Running(LinuxWorkerUnit recipe) => new(recipe.Unit.Value,
        "loaded", "active", "running", "/system.slice/" + recipe.Unit.Value, 4001, 4001, 0, 0,
        "65010", "65011", "exec", "control-group", true, recipe.RuntimeMicroseconds, recipe.StoppingMicroseconds);

    private static LinuxUnitProperties Exited(LinuxUnitProperties running, int status) => running with
    {
        MainPid = 0,
        ExecMainCode = 1,
        ExecMainStatus = status,
        ActiveState = status == 0 ? "active" : "failed",
        SubState = status == 0 ? "exited" : "failed",
    };

    private static LinuxUnitProperties Stopped(LinuxUnitProperties running) =>
        Exited(running, status: 0) with { ActiveState = "inactive", SubState = "dead" };

    // A zero ID and root path confirm that no job remains. Missing fields give no such assurance.
    private static LinuxUnitProperties StoppedWithNoPendingJob(LinuxWorkerUnit recipe) =>
        Stopped(Running(recipe)) with { JobId = 0, JobPath = "/" };

    private static LinuxWorkerUnit Create(SafeFileHandle output, SafeFileHandle error, string socket = "/run/broker/control.sock",
        uint uid = 65010, uint gid = 65011, string entry = "/run/tool/appsurface.dll", string outputParent = "/run/output",
        TimeSpan? allowance = null, TimeSpan? stopping = null, LinuxUnitName? worker = null, LinuxUnitName? owner = null,
        string runtimeHost = "/usr/share/dotnet/dotnet")
    {
        var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        return LinuxWorkerUnit.Create(
            worker: worker ?? LinuxUnitName.Create(LinuxUnitRole.Worker, id),
            owner: owner ?? LinuxUnitName.Create(LinuxUnitRole.Owner, id),
            runtimeHost: runtimeHost,
            managedEntry: entry,
            workerUid: uid,
            workerGid: gid,
            controlSocket: socket,
            toolRoot: "/run/tool",
            preparedSubjectRoot: "/run/subject",
            outputParent: outputParent,
            deniedSubjectResults: "/run/raw-results",
            remainingJobAllowance: allowance ?? TimeSpan.FromSeconds(30),
            stopping: stopping ?? TimeSpan.FromSeconds(5),
            stdout: output,
            stderr: error);
    }

    // Borrow only process-standard descriptor numbers: no writes, OS claims, or fake protected capabilities.
    private static SafeFileHandle BorrowedOutput() => new(new IntPtr(1), ownsHandle: false);
    private static SafeFileHandle BorrowedError() => new(new IntPtr(2), ownsHandle: false);

    private static void AssertClosed(Action action)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(action);
        Assert.Equal("ASEVD410", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("canary", error.Message, StringComparison.Ordinal);
    }
}
