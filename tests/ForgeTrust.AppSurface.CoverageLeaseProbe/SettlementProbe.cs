using System.Diagnostics;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using static ForgeTrust.AppSurface.Testing.ReceiptSettlementProtocol;
using static ProbeProcess;
using static ProbeRecords;

/// <summary>Runs receipt settlement and independently enrolled heartbeat scenarios.</summary>
internal static class SettlementProbe
{
    /// <summary>Reports an invalid settlement command and returns the usage exit code.</summary>
    internal static int Usage()
    {
        Console.Error.WriteLine("Invalid settlement probe arguments.");
        return 64;
    }

    /// <summary>Establishes receipt authority, joins the child session, and records settlement.</summary>
    /// <remarks>Publish the client PID before releasing it over stdin. A failed launch leaves no channel record.</remarks>
    internal static async Task<int> RunHolderAsync(string storeRoot, string repositoryNamespace, string key, string executionId, string recordRoot)
    {
        Directory.CreateDirectory(recordRoot);
        var store = OpenStore(storeRoot, repositoryNamespace);
        using var lease = AssertSingle(await store.AcquireAsync([key], CancellationToken.None));
        lease.EstablishAuthority(executionId);
        await using var lifetime = EvidenceChildLifetimeSession.Start(executionId);

        var clientStart = StartProbe("settlement-child-client", recordRoot);
        clientStart.RedirectStandardInput = true;
        foreach (var (name, value) in lifetime.Environment) clientStart.Environment[name] = value;
        using var childProcess = Process.Start(clientStart)
            ?? throw new InvalidOperationException("The settlement child client did not start.");
        WriteJson(TestPathUtils.PathUnder(recordRoot, ChannelFile), new ChannelRecord(executionId,
            lifetime.Environment[EvidenceChildLifetimeSession.NonceEnvironmentName], childProcess.Id));
        await childProcess.StandardInput.WriteLineAsync(executionId);
        childProcess.StandardInput.Close();
        Console.WriteLine($"holder-admitted execution={executionId} pid={Environment.ProcessId}");
        Console.Out.Flush();

        await childProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(35));
        var exitCode = childProcess.ExitCode;
        var settled = await lifetime.WaitForSettlementAsync(TimeSpan.FromSeconds(4), CancellationToken.None);
        if (!settled) return 70;
        lease.SettleExecution(executionId);
        var state = lease.ReadState();
        WriteJson(TestPathUtils.PathUnder(recordRoot, HolderSettledFile), new HolderSettlement(exitCode,
            lifetime.IsSettled, lifetime.IsUnknown, state?.InFlightExecutionId, state?.PayloadDirectoryName));
        Console.WriteLine($"holder-settled childExit={exitCode} sessionSettled={lifetime.IsSettled} unknown={lifetime.IsUnknown} flight={state?.InFlightExecutionId ?? "none"} payload={state?.PayloadDirectoryName ?? "none"}");
        return exitCode == 0 && lifetime.IsSettled ? 0 : 71;
    }

    /// <summary>Attempts receipt acquisition and records whether the factory was admitted.</summary>
    internal static async Task<int> RunContenderAsync(string storeRoot, string repositoryNamespace, string key, string factorySentinel)
    {
        var store = OpenStore(storeRoot, repositoryNamespace);
        using var lease = AssertSingle(await store.AcquireAsync([key], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15)));
        var state = lease.ReadState();
        var proposal = lease.ProposeReadReceipt();
        if (state?.InFlightExecutionId is { } inFlight && proposal.IsUnavailable && proposal.Reason == "unresolved-execution")
        {
            Console.WriteLine($"contender-refused flight={inFlight} reason={proposal.Reason} factoryStarts=0");
            return 0;
        }

        var executionId = "contender_" + Guid.NewGuid().ToString("N");
        lease.EstablishAuthority(executionId);
        File.WriteAllText(factorySentinel, "factory-started");
        lease.SettleExecution(executionId);
        Console.WriteLine($"contender-factory-started flight={state?.InFlightExecutionId ?? "none"}");
        return 2;
    }

    /// <summary>Exercises admission and settlement in a separate receipt store.</summary>
    internal static async Task<int> RunFreshDomainAsync(string storeRoot, string repositoryNamespace, string key, string factorySentinel)
    {
        var store = OpenStore(storeRoot, repositoryNamespace);
        using var lease = AssertSingle(await store.AcquireAsync([key], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15)));
        if (lease.ReadState()?.InFlightExecutionId is not null) return 3;
        var executionId = "fresh_" + Guid.NewGuid().ToString("N");
        lease.EstablishAuthority(executionId);
        File.WriteAllText(factorySentinel, "factory-started");
        lease.SettleExecution(executionId);
        Console.WriteLine("fresh-domain-allowed factoryStarts=1 settled=true");
        return 0;
    }

    /// <summary>Runs the owned heartbeat only after the holder has published the client's process ID.</summary>
    /// <returns>Exit code 5 if the holder closes stdin before confirming this execution.</returns>
    internal static async Task<int> RunChildClientAsync(string recordRoot)
    {
        var executionId = Environment.GetEnvironmentVariable(EvidenceChildLifetimeSession.ExecutionEnvironmentName)
            ?? throw new InvalidOperationException("Missing child execution identity.");
        var nonce = Environment.GetEnvironmentVariable(EvidenceChildLifetimeSession.NonceEnvironmentName)
            ?? throw new InvalidOperationException("Missing child session nonce.");
        // If the holder exits between Process.Start and publication, EOF prevents an untracked heartbeat.
        if (await Console.In.ReadLineAsync() != executionId) return 5;
        WriteJson(TestPathUtils.PathUnder(recordRoot, ClientFile), new ClientLaunch(Environment.ProcessId, executionId, nonce));
        var heartbeatExitCode = -1;
        string? channelFailure = null;
        try
        {
            heartbeatExitCode = await EvidenceOwnedChild.RunProcessAsync(
                StartProbe("settlement-heartbeat-child", recordRoot), CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or TimeoutException)
        {
            channelFailure = exception.GetType().Name;
            var completionPath = TestPathUtils.PathUnder(recordRoot, HeartbeatCompletedFile);
            if (File.Exists(completionPath))
            {
                var completion = JsonSerializer.Deserialize<HeartbeatCompletion>(File.ReadAllBytes(completionPath));
                if (completion is { ExitCode: 0 } && completion.ExecutionId == executionId && completion.Nonce == nonce)
                    heartbeatExitCode = completion.ExitCode;
            }
        }

        WriteJson(TestPathUtils.PathUnder(recordRoot, ClientCompletedFile), new ClientCompletion(
            Environment.ProcessId, executionId, nonce, heartbeatExitCode, channelFailure));
        return heartbeatExitCode is 0 or -1 ? 0 : 4;
    }

    /// <summary>Launches an independently enrolled descendant, optionally exiting before it.</summary>
    internal static async Task<int> RunIndependentHeartbeatRootAsync(string recordRoot, bool exitBeforeChild = false)
    {
        WriteJson(TestPathUtils.PathUnder(recordRoot, RootProcessFile), new RootProcess(Environment.ProcessId));
        // The descendant owns its own enrollment connection, which survives this root being terminated.
        using var child = Process.Start(StartProbe("settlement-enrolled-heartbeat", recordRoot))
            ?? throw new InvalidOperationException("The independently enrolled descendant did not start.");
        if (exitBeforeChild) return 0;
        await child.WaitForExitAsync();
        return child.ExitCode;
    }

    /// <summary>Enrolls the heartbeat as an owned child before running it.</summary>
    internal static async Task<int> RunEnrolledHeartbeatAsync(string recordRoot)
    {
        var exitCode = -1;
        await EvidenceOwnedChild.RunAsync(async _ => exitCode = await RunHeartbeatChildAsync(recordRoot), CancellationToken.None);
        return exitCode;
    }

    /// <summary>Appends heartbeats until the matching execution and nonce request a stop.</summary>
    internal static async Task<int> RunHeartbeatChildAsync(string recordRoot)
    {
        var executionId = Environment.GetEnvironmentVariable(EvidenceChildLifetimeSession.ExecutionEnvironmentName)
            ?? throw new InvalidOperationException("Missing child execution identity.");
        var nonce = Environment.GetEnvironmentVariable(EvidenceChildLifetimeSession.NonceEnvironmentName)
            ?? throw new InvalidOperationException("Missing child session nonce.");
        var stopPath = TestPathUtils.PathUnder(recordRoot, StopFile);
        var sequence = 0;
        while (true)
        {
            AppendJsonLine(TestPathUtils.PathUnder(recordRoot, HeartbeatFile), new Heartbeat(Environment.ProcessId,
                executionId, nonce, sequence++, DateTimeOffset.UtcNow));
            if (File.Exists(stopPath))
            {
                // Windows can observe the marker while the controller still has it open for writing.
                using var stop = new FileStream(stopPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stop);
                if (string.Equals(await reader.ReadToEndAsync(), FormatStopMarker(executionId, nonce), StringComparison.Ordinal))
                {
                    WriteJson(TestPathUtils.PathUnder(recordRoot, HeartbeatCompletedFile), new HeartbeatCompletion(
                        Environment.ProcessId, executionId, nonce, sequence));
                    return 0;
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(150));
        }
    }

    static EvidenceReceiptStore OpenStore(string root, string repositoryNamespace)
        => EvidenceReceiptStore.Open(new EvidenceReceiptStoreOptions
        {
            RootDirectory = root,
            RepositoryNamespace = repositoryNamespace,
            WaitTimeout = TimeSpan.FromSeconds(15),
        });

    static EvidenceReceiptStore.EvidenceReceiptKeyLease AssertSingle(IReadOnlyList<EvidenceReceiptStore.EvidenceReceiptKeyLease> leases)
        => leases.Count == 1 ? leases[0] : throw new InvalidOperationException("Expected exactly one acquired receipt key.");
}
