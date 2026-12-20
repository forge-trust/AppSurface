using System.Diagnostics;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using Xunit;
using static ForgeTrust.AppSurface.Testing.ReceiptSettlementProtocol;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class EvidenceReceiptSettlementProcessTests
{
    private static readonly TimeSpan ProcessDeadline = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private const int WindowsSharingViolation = unchecked((int)0x80070020);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalCompletion_JoinsCooperativeDescendantThenClearsOnlyMatchingFlight(bool useAppHost)
    {
        await using var fixture = await ReceiptSettlementFixture.StartAsync(useAppHost);
        var tree = fixture.Tree;
        var (executionId, nonce, _) = fixture.Channel;

        // Keep the controller's write handle open through a complete polling iteration.
        // The child must keep working until it sees the full execution ID and nonce.
        await using (var incompleteStop = new FileStream(tree.StopPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            await incompleteStop.WriteAsync(System.Text.Encoding.UTF8.GetBytes(FormatStopMarker(executionId, "")));
            await incompleteStop.FlushAsync();
            var latestSequence = ReadHeartbeats(tree, executionId, nonce).Max(static item => item.Sequence);
            var continued = await WaitForHeartbeatAfterAsync(tree, executionId, nonce, latestSequence + 1,
                "heartbeat progress while the partial stop marker is open");
            Assert.Equal(fixture.FirstHeartbeat.ProcessId, continued.ProcessId);
        }

        await fixture.RequestOwnedChildStopAsync();
        await WaitForExitAsync(fixture.HeartbeatProcess, "cooperative heartbeat child");
        await WaitForExitAsync(fixture.Client, "cooperative child client");
        await WaitForExitAsync(fixture.Holder, "settlement holder");

        var completion = await WaitForJsonAsync<ClientCompletion>(tree.ClientCompletedPath);
        Assert.Equal(0, completion.HeartbeatExitCode);
        Assert.Null(completion.ChannelFailure);
        var settled = await WaitForJsonAsync<HolderSettlement>(tree.HolderSettledPath);
        Assert.Equal(0, settled.ChildExitCode);
        Assert.True(settled.SessionSettled);
        Assert.False(settled.Unknown);
        Assert.Null(settled.InFlightExecutionId);
        Assert.Null(settled.PayloadDirectoryName);

        var final = ReadAuthority(tree);
        Assert.Null(final?.InFlightExecutionId);
        Assert.Null(final?.PayloadDirectoryName);
        Assert.Null(final?.OriginManifestDigest);
    }

    [Fact]
    public async Task KilledHolder_LeavesLiveChildAndDurableInFlightThatRefusesContender_UntilSeparateDomainRecovery()
    {
        await using var fixture = await ReceiptSettlementFixture.StartAsync();
        var tree = fixture.Tree;
        var (executionId, nonce, _) = fixture.Channel;

        fixture.Holder.Kill(entireProcessTree: false);
        await WaitForExitAsync(fixture.Holder, "holder root after non-tree kill");
        var afterExitSequence = ReadHeartbeats(tree, executionId, nonce).Max(static item => item.Sequence);
        var afterKill = await WaitForHeartbeatAfterAsync(tree, executionId, nonce, afterExitSequence,
            "heartbeat progress after holder termination");
        Assert.Equal(fixture.FirstHeartbeat.ProcessId, afterKill.ProcessId);
        Assert.False(fixture.HeartbeatProcess.HasExited);
        Assert.False(fixture.Client.HasExited);

        using var contender = StartProbe(true, "settlement-contender", tree.StoreRoot, tree.RepositoryNamespace,
            tree.Key, tree.FactorySentinel);
        var contenderOutput = await ReadProcessOutputAsync(contender, "receipt contender");
        Assert.Equal(0, contender.ExitCode);
        Assert.Equal($"contender-refused flight={executionId} reason=unresolved-execution factoryStarts=0", contenderOutput.Trim());
        Assert.False(File.Exists(tree.FactorySentinel));
        Assert.Equal(executionId, ReadAuthority(tree)?.InFlightExecutionId);

        await fixture.RequestOwnedChildStopAsync();
        await WaitForExitAsync(fixture.HeartbeatProcess, "nonce-stopped heartbeat child");
        await WaitForExitAsync(fixture.Client, "child client after holder loss");
        var completion = await WaitForJsonAsync<ClientCompletion>(tree.ClientCompletedPath);
        Assert.Equal(0, completion.HeartbeatExitCode);
        Assert.NotNull(completion.ChannelFailure);
        Assert.Equal(executionId, completion.ExecutionId);
        Assert.Equal(nonce, completion.Nonce);

        // Actual exit of both owned processes proves no further heartbeat can be produced.
        Assert.True(fixture.HeartbeatProcess.HasExited);
        Assert.True(fixture.Client.HasExited);
        Assert.NotEmpty(ReadHeartbeats(tree, executionId, nonce));

        // Settlement of descendants does not confer ownership of the abandoned execution marker.
        Assert.Equal(executionId, ReadAuthority(tree)?.InFlightExecutionId);

        using var freshDomain = StartProbe(true, "settlement-fresh-domain", tree.FreshStoreRoot,
            tree.RepositoryNamespace, tree.Key, tree.FreshFactorySentinel);
        var freshOutput = await ReadProcessOutputAsync(freshDomain, "separate-store recovery control");
        Assert.Equal(0, freshDomain.ExitCode);
        Assert.Equal("fresh-domain-allowed factoryStarts=1 settled=true", freshOutput.Trim());
        Assert.Equal("factory-started", await File.ReadAllTextAsync(tree.FreshFactorySentinel));
        Assert.Null(EvidenceReceiptQuota.ReadAuthority(tree.FreshStoreRoot, tree.RepositoryNamespace, tree.Key)?.InFlightExecutionId);
        Assert.Equal(executionId, ReadAuthority(tree)?.InFlightExecutionId);
    }

    [Fact]
    public void ReadHeartbeats_ObservesOnlyCompleteRecordsWhileWriterRemainsOpen()
    {
        using var tree = SettlementTree.Create();
        const string nonce = "owned-heartbeat-nonce";
        using var stream = new FileStream(tree.HeartbeatPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        var first = new Heartbeat(Environment.ProcessId, tree.ExecutionId, nonce, 1, DateTimeOffset.UnixEpoch);
        var second = first with { Sequence = 2 };
        var serialized = JsonSerializer.Serialize(second);

        writer.WriteLine(JsonSerializer.Serialize(first));
        writer.Write(serialized[..^1]);
        Assert.Equal(first, Assert.Single(ReadHeartbeats(tree, tree.ExecutionId, nonce)));

        writer.WriteLine(serialized[^1..]);
        Assert.Equal(new[] { first, second }, ReadHeartbeats(tree, tree.ExecutionId, nonce));
        Assert.Empty(ReadHeartbeats(tree, "different-execution", nonce));
        Assert.Empty(ReadHeartbeats(tree, tree.ExecutionId, "different-nonce"));
    }

    [Fact]
    public void ReadHeartbeats_RejectsMalformedCompletedRecords()
    {
        using var tree = SettlementTree.Create();
        using var stream = new FileStream(tree.HeartbeatPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream) { AutoFlush = true };
        writer.WriteLine("{malformed}");

        Assert.Throws<JsonException>(() => ReadHeartbeats(tree, tree.ExecutionId, "nonce"));
    }

    [Fact]
    public async Task WaitUntilAsync_ReportsReadinessDescriptionWhenDeadlineExpires()
    {
        using var deadline = new CancellationTokenSource();
        deadline.Cancel();

        var timeout = await Assert.ThrowsAsync<TimeoutException>(() =>
            WaitUntilAsync<string>(static () => null, static value => value is not null,
                "partial stop marker readiness", deadline.Token));

        Assert.Contains("partial stop marker readiness", timeout.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<OperationCanceledException>(timeout.InnerException);
    }

    [CoverageWindowsFact]
    public async Task WaitForJsonAsync_WaitsForExclusiveWindowsHandleToRelease()
    {
        using var tree = SettlementTree.Create();
        var expected = new ChannelRecord(tree.ExecutionId, "nonce", Environment.ProcessId);
        Task<ChannelRecord> observed;
        using (var locked = new FileStream(tree.ChannelPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(locked, expected);
            locked.Flush();
            observed = WaitForJsonAsync<ChannelRecord>(tree.ChannelPath);
            Assert.False(observed.IsCompleted);
        }

        Assert.Equal(expected, await observed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartAsync_CleansUpAfterPartialStartupFailure(bool launchFails)
    {
        SettlementTree? tree = null;
        var stopped = false;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiptSettlementFixture.StartAsync(
            createdTree =>
            {
                tree = createdTree;
                if (launchFails) throw new InvalidOperationException("launch failed");
                return new Process();
            },
            _ => throw new InvalidOperationException("admission failed"),
            _ =>
            {
                stopped = true;
                return Task.CompletedTask;
            }));

        Assert.Equal(launchFails ? "launch failed" : "admission failed", failure.Message);
        Assert.Equal(!launchFails, stopped);
        Assert.NotNull(tree);
        Assert.False(Directory.Exists(tree.Root));
    }

    [Fact]
    public async Task ClientDoesNotStartAHeartbeatIfHolderExitsBeforeReleasingIt()
    {
        using var tree = SettlementTree.Create();
        var info = new ProcessStartInfo(TestDotnetHost.ResolveExisting()) { RedirectStandardInput = true };
        info.Environment[EvidenceChildLifetimeSession.ExecutionEnvironmentName] = tree.ExecutionId;
        info.Environment[EvidenceChildLifetimeSession.NonceEnvironmentName] = "nonce";
        using var client = StartProbe(info, false, [ProbeAssemblyPath(), "settlement-child-client", tree.RecordRoot]);
        client.StandardInput.Close();
        await WaitForExitAsync(client, "client after loss of its holder");

        Assert.Equal(5, client.ExitCode);
        Assert.False(File.Exists(tree.ClientPath));
        Assert.False(File.Exists(tree.HeartbeatPath));
    }

    [Fact]
    public async Task StartAsync_CleansUpWhenClientExitsBeforePublishingItsLaunch()
    {
        using var client = StartProbe("environment-clear");
        await WaitForExitAsync(client, "client that exited before enrollment");
        SettlementTree? tree = null;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiptSettlementFixture.StartAsync(
            createdTree =>
            {
                tree = createdTree;
                var channel = new ChannelRecord(tree.ExecutionId, "nonce", client.Id);
                File.WriteAllBytes(tree.ChannelPath, JsonSerializer.SerializeToUtf8Bytes(channel));
                return new Process();
            },
            _ => throw new InvalidOperationException("admission failed"),
            _ => Task.CompletedTask));

        Assert.Equal("admission failed", failure.Message);
        Assert.NotNull(tree);
        Assert.False(Directory.Exists(tree.Root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartAsync_RetainsTreeWhenHolderExitCannotBeConfirmed(bool fatalCleanup)
    {
        SettlementTree? tree = null;
        Exception cleanupFailure = fatalCleanup
            ? new BadImageFormatException("invalid holder image")
            : new TimeoutException("holder exit unconfirmed");
        var failure = await Record.ExceptionAsync(() => ReceiptSettlementFixture.StartAsync(
            createdTree =>
            {
                tree = createdTree;
                return new Process();
            },
            _ => throw new InvalidOperationException("admission failed"),
            _ => throw cleanupFailure));

        // The injected holder never started, so this test can safely remove the retained tree.
        using var retainedTree = tree;
        Assert.NotNull(retainedTree);
        Assert.True(Directory.Exists(retainedTree.Root));
        if (fatalCleanup)
        {
            Assert.Same(cleanupFailure, failure);
        }
        else
        {
            Assert.Collection(Assert.IsType<AggregateException>(failure).InnerExceptions,
                startup => Assert.Equal("admission failed", Assert.IsType<InvalidOperationException>(startup).Message),
                cleanup => Assert.Same(cleanupFailure, cleanup));
        }
    }

    private sealed class ReceiptSettlementFixture : IAsyncDisposable
    {
        private readonly Func<Process, Task> _stopHolder;
        private Process? _holder;
        private Process? _client;
        private Process? _heartbeat;
        private ChannelRecord? _channel;
        private Heartbeat? _firstHeartbeat;

        private ReceiptSettlementFixture(Func<Process, Task> stopHolder)
        {
            _stopHolder = stopHolder;
            Tree = SettlementTree.Create();
        }

        internal SettlementTree Tree { get; }
        internal Process Holder => _holder ?? throw new InvalidOperationException("Holder not started.");
        internal Process Client => _client ?? throw new InvalidOperationException("Client not observed.");
        internal Process HeartbeatProcess => _heartbeat ?? throw new InvalidOperationException("Heartbeat not observed.");
        internal ChannelRecord Channel => _channel ?? throw new InvalidOperationException("Channel not observed.");
        internal Heartbeat FirstHeartbeat => _firstHeartbeat ?? throw new InvalidOperationException("Heartbeat not observed.");

        /// <summary>Returns an admitted holder and its live descendants. Dispose with await using.</summary>
        internal static Task<ReceiptSettlementFixture> StartAsync(bool useAppHost = false)
            => StartAsync(tree => StartHolder(tree, useAppHost), WaitForHolderAdmissionAsync, StopHolderAsync);

        /// <summary>
        /// Starts and observes the owned processes, cleaning up on any startup failure. The delegates
        /// allow tests to simulate launch, admission and exit failures without starting processes.
        /// The caller owns the returned fixture and must dispose it asynchronously.
        /// </summary>
        internal static async Task<ReceiptSettlementFixture> StartAsync(
            Func<SettlementTree, Process> startHolder, Func<Process, Task> waitForAdmission, Func<Process, Task> stopHolder)
        {
            var fixture = new ReceiptSettlementFixture(stopHolder);
            try
            {
                fixture._holder = startHolder(fixture.Tree);
                await waitForAdmission(fixture._holder);
                var channel = await fixture.ReadChannelAsync();
                fixture._client = Process.GetProcessById(channel.ClientProcessId);
                await fixture.VerifyClientLaunchAsync();
                fixture._firstHeartbeat = await WaitForHeartbeatAsync(fixture.Tree, channel.ExecutionId, channel.Nonce);
                fixture._heartbeat = Process.GetProcessById(fixture._firstHeartbeat.ProcessId);
                return fixture;
            }
            catch (Exception startupFailure)
            {
                try
                {
                    await fixture.DisposeAsync();
                }
                catch (Exception cleanupFailure) when (ExceptionFilters.IsNonFatal(cleanupFailure))
                {
                    throw new AggregateException("Receipt settlement startup and cleanup both failed.", startupFailure, cleanupFailure);
                }

                throw;
            }
        }

        private async Task<ChannelRecord> ReadChannelAsync()
        {
            var channel = await WaitForJsonAsync<ChannelRecord>(Tree.ChannelPath);
            Assert.Equal(Tree.ExecutionId, channel.ExecutionId);
            _channel ??= channel;
            Assert.Equal(_channel, channel);
            return channel;
        }

        private async Task VerifyClientLaunchAsync()
        {
            var launch = await WaitForJsonAsync<ClientLaunch>(Tree.ClientPath);
            Assert.Equal(Channel.ExecutionId, launch.ExecutionId);
            Assert.Equal(Channel.Nonce, launch.Nonce);
            Assert.Equal(Channel.ClientProcessId, launch.ProcessId);
        }

        /// <summary>Requests a cooperative stop only after verifying the channel and the child's heartbeat.</summary>
        internal async Task RequestOwnedChildStopAsync()
        {
            var (executionId, nonce, _) = await ReadChannelAsync();
            var heartbeat = await WaitForHeartbeatAsync(Tree, executionId, nonce);
            Assert.Equal(nonce, heartbeat.Nonce);
            await File.WriteAllTextAsync(Tree.StopPath, FormatStopMarker(executionId, nonce));
        }

        private async Task JoinDescendantsAsync()
        {
            // The holder publishes the PID before releasing the client. A failed client may
            // never write its own launch record, so cleanup must use the holder's record.
            if (File.Exists(Tree.ChannelPath))
            {
                var (executionId, nonce, clientId) = await ReadChannelAsync();
                await File.WriteAllTextAsync(Tree.StopPath, FormatStopMarker(executionId, nonce));
                _client ??= TryOpenRecordedProcess(clientId);
                if (_client is { HasExited: false }) await WaitForExitAsync(_client, "owned child client during cleanup");

                var ownedHeartbeat = ReadHeartbeats(Tree, executionId, nonce).FirstOrDefault();
                if (ownedHeartbeat is not null) _heartbeat ??= TryOpenRecordedProcess(ownedHeartbeat.ProcessId);
            }

            if (_heartbeat is { HasExited: false }) await WaitForExitAsync(_heartbeat, "owned heartbeat during cleanup");
        }

        public async ValueTask DisposeAsync()
        {
            using var holder = _holder;
            try
            {
                if (holder is not null)
                {
                    await _stopHolder(holder);
                    await JoinDescendantsAsync();
                }

                // Keep the records if process exit could not be confirmed.
                Tree.Dispose();
            }
            finally
            {
                // JoinDescendantsAsync can open either handle during failed startup.
                _heartbeat?.Dispose();
                _client?.Dispose();
            }
        }
    }

    private static Process StartHolder(SettlementTree tree, bool useAppHost)
    {
        string[] arguments = ["settlement-holder", tree.StoreRoot, tree.RepositoryNamespace, tree.Key, tree.ExecutionId, tree.RecordRoot];
        if (!useAppHost) return StartProbe(true, arguments);

        // Exercise the Windows apphost name on every OS. On Windows it already exists beside the DLL.
        var assembly = ProbeAssemblyPath();
        var name = Path.GetFileNameWithoutExtension(assembly) + ".exe";
        var executable = OperatingSystem.IsWindows()
            ? TestPathUtils.PathUnder(Path.GetDirectoryName(assembly)!, name)
            : CoverageLeaseProbeStager.Stage(TestPathUtils.PathUnder(tree.Root, "apphost"), name);
        return StartProbe(new ProcessStartInfo(executable), true, arguments);
    }

    private static async Task WaitForHolderAdmissionAsync(Process holder)
    {
        using var timeout = new CancellationTokenSource(ProcessDeadline);
        var line = await holder.StandardOutput.ReadLineAsync(timeout.Token);
        Assert.StartsWith("holder-admitted execution=", line, StringComparison.Ordinal);
    }

    private static async Task<Heartbeat> WaitForHeartbeatAsync(SettlementTree tree, string executionId, string nonce)
        => await WaitUntilAsync(() => ReadHeartbeats(tree, executionId, nonce).FirstOrDefault(),
            static heartbeat => heartbeat is not null, "first nonce-bound child heartbeat");

    private static async Task<Heartbeat> WaitForHeartbeatAfterAsync(
        SettlementTree tree, string executionId, string nonce, int sequence, string description)
        => await WaitUntilAsync(() => ReadHeartbeats(tree, executionId, nonce).LastOrDefault(),
            heartbeat => heartbeat is not null && heartbeat.Sequence > sequence, description);

    private static IReadOnlyList<Heartbeat> ReadHeartbeats(SettlementTree tree, string executionId, string nonce)
    {
        if (!File.Exists(tree.HeartbeatPath)) return [];
        using var stream = new FileStream(tree.HeartbeatPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        var contents = reader.ReadToEnd();
        var completeRecords = contents[..(contents.LastIndexOf('\n') + 1)];
        return completeRecords.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => JsonSerializer.Deserialize<Heartbeat>(line))
            .Where(item => item is not null && item.ExecutionId == executionId && item.Nonce == nonce)
            .Select(static item => item!)
            .ToArray();
    }

    private static Task<T> WaitForJsonAsync<T>(string path)
    {
        return WaitUntilAsync(ReadPublishedRecord, static value => value is not null, Path.GetFileName(path));

        T? ReadPublishedRecord()
        {
            try
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return JsonSerializer.Deserialize<T>(stream);
            }
            catch (FileNotFoundException) { return default; }
            catch (IOException exception) when (OperatingSystem.IsWindows() && exception.HResult == WindowsSharingViolation)
            {
                return default;
            }
        }
    }

    private static async Task<T> WaitUntilAsync<T>(Func<T?> read, Func<T?, bool> ready, string description)
    {
        using var timeout = new CancellationTokenSource(ProcessDeadline);
        return await WaitUntilAsync(read, ready, description, timeout.Token);
    }

    private static async Task<T> WaitUntilAsync<T>(
        Func<T?> read, Func<T?, bool> ready, string description, CancellationToken deadlineToken)
    {
        try
        {
            while (true)
            {
                deadlineToken.ThrowIfCancellationRequested();
                var value = read();
                if (ready(value)) return value!;
                await Task.Delay(PollInterval, deadlineToken);
            }
        }
        catch (OperationCanceledException exception) when (deadlineToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {description} within {ProcessDeadline}.", exception);
        }
    }

    private static async Task WaitForExitAsync(Process process, string description)
    {
        using var timeout = new CancellationTokenSource(ProcessDeadline);
        await process.WaitForExitAsync(timeout.Token);
        Assert.True(process.HasExited, $"{description} did not exit within {ProcessDeadline}.");
    }

    private static async Task<string> ReadProcessOutputAsync(Process process, string description)
    {
        using var timeout = new CancellationTokenSource(ProcessDeadline);
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        var output = await stdout;
        var error = await stderr;
        Assert.True(process.ExitCode == 0, $"{description} failed with exit code {process.ExitCode}: {error}");
        Assert.Empty(error);
        return output;
    }

    private static Process StartProbe(params string[] arguments) => StartProbe(false, arguments);

    private static Process StartProbe(bool redirectOutput, params string[] arguments)
    {
        var info = new ProcessStartInfo(TestDotnetHost.ResolveExisting());
        info.ArgumentList.Add(ProbeAssemblyPath());
        return StartProbe(info, redirectOutput, arguments);
    }

    private static Process StartProbe(ProcessStartInfo info, bool redirectOutput, string[] arguments)
    {
        info.UseShellExecute = false;
        info.RedirectStandardOutput = redirectOutput;
        info.RedirectStandardError = redirectOutput;
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("The receipt settlement probe did not start.");
    }

    private static string ProbeAssemblyPath()
    {
        var probe = CoverageLeaseProbeStager.ResolveAssemblyPath();
        Assert.True(File.Exists(probe), $"The receipt settlement probe was not built: {probe}");
        return probe;
    }

    private static EvidenceReceiptState? ReadAuthority(SettlementTree tree)
        => EvidenceReceiptQuota.ReadAuthority(tree.StoreRoot, tree.RepositoryNamespace, tree.Key);

    private static async Task StopHolderAsync(Process holder)
    {
        if (!holder.HasExited)
        {
            holder.Kill(entireProcessTree: false);
            using var holderTimeout = new CancellationTokenSource(ProcessDeadline);
            await holder.WaitForExitAsync(holderTimeout.Token);
        }
        if (!holder.HasExited) throw new InvalidOperationException("Owned receipt holder remained alive after cleanup.");
    }

    private static Process? TryOpenRecordedProcess(int processId)
    {
        try { return Process.GetProcessById(processId); }
        catch (ArgumentException) { return null; }
    }

    private sealed class SettlementTree : IDisposable
    {
        private SettlementTree(string root, string executionId)
        {
            Root = root;
            ExecutionId = executionId;
            StoreRoot = TestPathUtils.PathUnder(root, "store");
            FreshStoreRoot = TestPathUtils.PathUnder(root, "fresh-store");
            RecordRoot = TestPathUtils.PathUnder(root, "records");
            Directory.CreateDirectory(RecordRoot);
        }

        internal string Root { get; }
        internal string ExecutionId { get; }
        internal string StoreRoot { get; }
        internal string FreshStoreRoot { get; }
        internal string RecordRoot { get; }
        internal string RepositoryNamespace { get; } = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("settlement-repo"u8));
        internal string Key { get; } = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("settlement-key"u8));
        internal string ChannelPath => TestPathUtils.PathUnder(RecordRoot, ChannelFile);
        internal string ClientPath => TestPathUtils.PathUnder(RecordRoot, ClientFile);
        internal string ClientCompletedPath => TestPathUtils.PathUnder(RecordRoot, ClientCompletedFile);
        internal string HeartbeatPath => TestPathUtils.PathUnder(RecordRoot, HeartbeatFile);
        internal string StopPath => TestPathUtils.PathUnder(RecordRoot, StopFile);
        internal string HolderSettledPath => TestPathUtils.PathUnder(RecordRoot, HolderSettledFile);
        internal string FactorySentinel => TestPathUtils.PathUnder(RecordRoot, FactoryFile);
        internal string FreshFactorySentinel => TestPathUtils.PathUnder(RecordRoot, FreshFactoryFile);

        internal static SettlementTree Create()
            => new(TestPathUtils.PathUnder(Path.GetTempPath(), "evidence-receipt-settlement-" + Guid.NewGuid().ToString("N")),
                "exec_" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }

}
