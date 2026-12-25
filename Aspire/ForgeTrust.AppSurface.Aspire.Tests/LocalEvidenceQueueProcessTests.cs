using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using ForgeTrust.AppSurface.Evidence.Validation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit.Abstractions;
using static ForgeTrust.AppSurface.Testing.TestPathUtils;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Exercises the real queue in separate processes with controlled producers in linked worktrees.</summary>
[Collection("Native evidence program")]
[Trait("TestHost", "native-consumer")]
public sealed class LocalEvidenceQueueProcessTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EightWorktrees_EnterInOrderAfterCancellationOrMovedBase(bool moveBase)
    {
        await using var fixture = await QueueFixture.CreateAsync(output);
        var workers = new List<Worker>();
        for (var number = 1; number <= 4; number++)
        {
            var worker = fixture.Start(number);
            workers.Add(worker);
            await worker.ExpectAsync("entered");
        }

        for (var number = 5; number <= 8; number++)
        {
            var worker = fixture.Start(number, checkBase: moveBase && number == 5);
            workers.Add(worker);
            // The report is sent only after the ticket is persisted.
            await worker.ExpectAsync("waiting");
        }

        if (moveBase)
            await fixture.MoveBaseAsync();
        else
        {
            await workers[5].CancelAsync();
            await workers[5].ExpectAsync("cancelled");
            await workers[5].FinishAsync();
        }

        int[] successors = [moveBase ? 6 : 5, 7, 8];
        for (var index = 0; index < 3; index++)
        {
            await workers[index].SendAsync("release");
            await workers[index].ExpectAsync("left");
            await workers[index].FinishAsync();
            if (moveBase && index == 0)
            {
                await workers[4].ExpectAsync("stale");
                await workers[4].FinishAsync();
            }
            await workers[successors[index] - 1].ExpectAsync("entered");
        }

        foreach (var number in successors.Prepend(4))
        {
            await workers[number - 1].SendAsync("release");
            await workers[number - 1].ExpectAsync("left");
            await workers[number - 1].FinishAsync();
        }

        fixture.AssertTrace([1, 2, 3, 4, .. successors]);
    }

    [Fact]
    public async Task KilledWaiter_LeavesCheckoutAvailableAndDoesNotBlockTheNextTicket()
    {
        await using var fixture = await QueueFixture.CreateAsync(output);
        var active = new List<Worker>();
        for (var number = 1; number <= 4; number++)
        {
            var worker = fixture.Start(number);
            active.Add(worker);
            await worker.ExpectAsync("entered");
        }

        var killed = fixture.Start(5);
        await killed.ExpectAsync("waiting");
        Assert.False(File.Exists(fixture.Marker(5)));
        await fixture.AssertCheckoutBusyAsync(5);
        var next = fixture.Start(6);
        await next.ExpectAsync("waiting");
        killed.Kill();
        await killed.FinishAsync(expectSuccess: false);
        Assert.False(File.Exists(fixture.Marker(5)));
        await fixture.AssertCheckoutAvailableAsync(5);

        var retry = fixture.Start(5);
        await retry.ExpectAsync("waiting");
        await active[0].SendAsync("release");
        await active[0].ExpectAsync("left");
        await active[0].FinishAsync();
        await next.ExpectAsync("entered");
        await next.SendAsync("release");
        await next.ExpectAsync("left");
        await next.FinishAsync();
        await retry.ExpectAsync("entered");
        await retry.SendAsync("release");
        await retry.ExpectAsync("left");
        await retry.FinishAsync();
        foreach (var worker in active.Skip(1))
        {
            await worker.SendAsync("release");
            await worker.ExpectAsync("left");
            await worker.FinishAsync();
        }

        fixture.AssertTrace([1, 2, 3, 4, 6, 5]);
    }

    [Fact]
    public async Task KilledOwner_KeepsSlotUntilChildExitsAndExactOwnerIsRecovered()
    {
        await using var fixture = await QueueFixture.CreateAsync(output);
        var owner = fixture.Start(1, child: true);
        var entered = await owner.ExpectAsync("entered");
        var child = await owner.ExpectAsync("child");
        Assert.True(entered.Slot is >= 1 and <= 4);
        Assert.NotEqual(Guid.Empty, entered.Owner);
        using var childProcess = Process.GetProcessById(child.Pid);
        Assert.False(childProcess.HasExited);
        Assert.ThrowsAny<IOException>(() => LocalEvidenceProducerGate.Recover(fixture.Queue, entered.Slot, entered.Owner));

        var active = new List<Worker>();
        for (var number = 2; number <= 4; number++)
        {
            var worker = fixture.Start(number);
            active.Add(worker);
            await worker.ExpectAsync("entered");
        }

        owner.Kill(); // Deliberately leave the independently running child alive.
        await owner.FinishAsync(expectSuccess: false);
        Assert.False(childProcess.HasExited);
        Assert.True(File.Exists(fixture.Marker(1)));
        var marker = await File.ReadAllBytesAsync(fixture.Marker(1));
        await fixture.AssertChildWritesAgainAsync(childProcess);
        var next = fixture.Start(5);
        await next.ExpectAsync("waiting");
        // A healthy slot can still be released while the abandoned slot stays reserved.
        await active[0].SendAsync("release");
        await active[0].ExpectAsync("left");
        await active[0].FinishAsync();
        await next.ExpectAsync("entered");
        Assert.NotEqual(entered.Slot, next.LastEntered!.Slot);
        Assert.ThrowsAny<IOException>(() => LocalEvidenceProducerGate.Recover(fixture.Queue, entered.Slot, Guid.NewGuid()));

        await File.WriteAllTextAsync(fixture.ChildRelease, "stop");
        await WaitForChildExitAsync(childProcess);
        LocalEvidenceProducerGate.Recover(fixture.Queue, entered.Slot, entered.Owner);
        Assert.ThrowsAny<IOException>(() => LocalEvidenceProducerGate.Recover(fixture.Queue, entered.Slot, entered.Owner));
        Assert.Equal(marker, await File.ReadAllBytesAsync(fixture.Marker(1)));
        await fixture.AssertCheckoutBlockedByMarkerAsync(1);
        await next.SendAsync("release");
        await next.ExpectAsync("left");
        await next.FinishAsync();
        var recovered = fixture.Start(6);
        Assert.Equal(entered.Slot, (await recovered.ExpectAsync("entered")).Slot);
        await recovered.SendAsync("release");
        await recovered.ExpectAsync("left");
        await recovered.FinishAsync();
        foreach (var worker in active.Skip(1))
        {
            await worker.SendAsync("release");
            await worker.ExpectAsync("left");
            await worker.FinishAsync();
        }

        // The killed producer has no 'left' event because its process was terminated.
        fixture.AssertTrace([1, 2, 3, 4, 5, 6]);
    }

    private sealed record Event(string Kind, int Number, int Slot, Guid Owner, int Pid, string? Message, long Ticket);
    private sealed record TraceEntry(string Kind, int Number, int Slot, Guid Owner, long Ticket);

    private static async Task WaitForChildExitAsync(Process child)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!child.HasExited)
        {
            // An orphan can remain a zombie under a Linux container's init process.
            // A zombie has exited and cannot write, even before its parent reaps it.
            if (OperatingSystem.IsLinux())
            {
                var stat = PathUnder("/proc", child.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), "stat");
                try
                {
                    var contents = await File.ReadAllTextAsync(stat, timeout.Token);
                    var endOfName = contents.LastIndexOf(')');
                    if (endOfName >= 0 && contents.Length > endOfName + 2 && contents[endOfName + 2] == 'Z') return;
                }
                catch (FileNotFoundException) { return; }
                catch (DirectoryNotFoundException) { return; }
            }
            await Task.Delay(50, timeout.Token);
        }
    }

    private sealed class Worker(Process process, int number) : IAsyncDisposable
    {
        private readonly Channel<Event> _events = Channel.CreateUnbounded<Event>();
        private Task<string>? _errors;
        private Task? _pump;
        internal Event? LastEntered { get; private set; }
        internal List<Event> History { get; } = [];

        internal void StartReading()
        {
            _errors = process.StandardError.ReadToEndAsync();
            _pump = ReadEventsAsync();
        }

        private async Task ReadEventsAsync()
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    var entry = JsonSerializer.Deserialize<Event>(line)
                        ?? throw new InvalidDataException("Empty worker event.");
                    lock (History) History.Add(entry);
                    if (entry.Kind == "entered") LastEntered = entry;
                    await _events.Writer.WriteAsync(entry);
                }
                _events.Writer.TryComplete();
            }
            catch (Exception exception) { _events.Writer.TryComplete(exception); }
        }

        internal async Task<Event> ExpectAsync(string kind)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try
            {
                while (true)
                {
                    var entry = await _events.Reader.ReadAsync(timeout.Token);
                    if (entry.Kind == kind) return entry;
                    if (entry.Kind is not ("report" or "waiting"))
                        throw new InvalidOperationException($"Worker {number} emitted {entry.Kind} while expecting {kind}.");
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException)
            {
                throw new TimeoutException($"Worker {number} did not emit {kind}. " +
                    (process.HasExited && _errors is not null ? await _errors : ""), exception);
            }
        }

        internal async Task SendAsync(string command)
        {
            await process.StandardInput.WriteLineAsync(command);
            await process.StandardInput.FlushAsync();
        }

        internal async Task CancelAsync()
        {
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                using var signal = Process.Start(new ProcessStartInfo("/bin/kill")
                {
                    UseShellExecute = false,
                    ArgumentList = { "-TERM", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) }
                }) ?? throw new IOException("Could not signal the queued worker.");
                await signal.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(0, signal.ExitCode);
            }
            else await SendAsync("cancel");
        }

        internal void Kill() => process.Kill();

        internal async Task FinishAsync(bool expectSuccess = true)
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            if (_pump is not null) await _pump;
            if (expectSuccess)
                Assert.True(process.ExitCode == 0, $"Worker {number} failed: {(_errors is null ? "" : await _errors)}");
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                if (_pump is not null) await _pump;
            }
            finally { process.Dispose(); }
        }
    }

    private sealed class QueueFixture(ITestOutputHelper output) : IAsyncDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("local-queue-process-").FullName;
        private readonly List<Worker> _workers = [];
        private readonly Dictionary<int, (string Checkout, string Git)> _trees = [];
        internal string Queue => PathUnder(_root, "queue");
        private string Trace => PathUnder(_root, "trace.jsonl");
        private string Probe => PathUnder(_root, "probe.dll");
        private string RuntimeConfig => PathUnder(_root, "probe.runtimeconfig.json");
        internal string ChildRelease => PathUnder(_root, "child-release");
        private string ChildReady => PathUnder(_root, "child-ready");
        private string Heartbeat => PathUnder(_root, "heartbeat");

        internal static async Task<QueueFixture> CreateAsync(ITestOutputHelper output)
        {
            var fixture = new QueueFixture(output);
            try
            {
                fixture.CompileProbe();
                var repo = Directory.CreateDirectory(PathUnder(fixture._root, "repo")).FullName;
                await LocalEvidenceGitTestCommands.RunAsync(repo, "init", "--template=", "--quiet");
                await File.WriteAllTextAsync(PathUnder(repo, ".gitignore"), "TestResults/\n");
                await LocalEvidenceGitTestCommands.RunAsync(repo, "add", ".gitignore");
                await LocalEvidenceGitTestCommands.RunAsync(repo, "-c", "user.name=Queue Test", "-c",
                    "user.email=queue@example.invalid", "-c", "commit.gpgsign=false", "commit",
                    "--allow-empty", "--quiet", "-m", "Queue fixture");
                var head = await LocalEvidenceGitTestCommands.RunAsync(repo, "rev-parse", "HEAD");
                await LocalEvidenceGitTestCommands.RunAsync(repo, "update-ref", "refs/heads/queue-base", head);
                for (var number = 1; number <= 8; number++)
                {
                    var checkout = PathUnder(fixture._root, "worktree-" + number);
                    await LocalEvidenceGitTestCommands.RunAsync(repo, "worktree", "add", "--detach", "--quiet", checkout, head);
                    var git = await LocalEvidenceGitTestCommands.RunAsync(checkout, "rev-parse", "--absolute-git-dir");
                    fixture._trees.Add(number, (checkout, git));
                }

                File.WriteAllText(fixture.Trace, "");
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        internal string Marker(int number) =>
            PathUnder(_trees[number].Git, "appsurface-local-evidence", "run.pending-cleanup");

        internal async Task MoveBaseAsync()
        {
            // Advance only the comparison ref. The workers stay detached at the original merge base.
            var repo = PathUnder(_root, "repo");
            await LocalEvidenceGitTestCommands.RunAsync(repo, "-c", "user.name=Queue Test", "-c",
                "user.email=queue@example.invalid", "-c", "commit.gpgsign=false", "commit",
                "--allow-empty", "--quiet", "-m", "Move comparison");
            await LocalEvidenceGitTestCommands.RunAsync(repo, "update-ref", "refs/heads/queue-base", "HEAD");
        }

        internal Worker Start(int number, bool child = false, bool checkBase = false)
        {
            var tree = _trees[number];
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = tree.Checkout
            };
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add("--runtimeconfig");
            start.ArgumentList.Add(RuntimeConfig);
            start.ArgumentList.Add(Probe);
            start.Environment["QUEUE_PROBE_ROOT"] = _root;
            start.Environment["QUEUE_PROBE_QUEUE"] = Queue;
            start.Environment["QUEUE_PROBE_CHECKOUT"] = tree.Checkout;
            start.Environment["QUEUE_PROBE_GIT"] = tree.Git;
            start.Environment["QUEUE_PROBE_TRACE"] = Trace;
            start.Environment["QUEUE_PROBE_RELEASE"] = ChildRelease;
            start.Environment["QUEUE_PROBE_READY"] = ChildReady;
            start.Environment["QUEUE_PROBE_HEARTBEAT"] = Heartbeat;
            start.Environment["QUEUE_PROBE_CONFIG"] = RuntimeConfig;
            start.Environment["QUEUE_PROBE_TEST_ASSEMBLY"] = typeof(LocalEvidenceQueueProcessTests).Assembly.Location;
            start.Environment["QUEUE_PROBE_NUMBER"] = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["QUEUE_PROBE_MODE"] = checkBase ? "check-base" : child ? "with-child" : "producer";
            if (checkBase)
            {
                var source = Directory.CreateDirectory(PathUnder(tree.Checkout, "src")).FullName;
                File.WriteAllText(PathUnder(source, "change.cs"), "class Change { }");
                start.Environment["QUEUE_PROBE_POLICY"] = PathUnder(FindRepoRoot(AppContext.BaseDirectory), ".github", "evidence.policy.json");
            }
            var process = Process.Start(start) ?? throw new IOException("Could not start queue probe.");
            var worker = new Worker(process, number);
            _workers.Add(worker);
            worker.StartReading();
            return worker;
        }

        internal async Task AssertCheckoutBusyAsync(int number)
        {
            var tree = _trees[number];
            await Assert.ThrowsAnyAsync<IOException>(() => LocalEvidenceOutput.RunAsync(tree.Checkout, "local-plan",
                tree.Git, (_, _) => Task.FromResult(LocalEvidenceOutput.RunOutcome.NoChanges),
                PathUnder(_root, "unused-output")));
        }

        internal async Task AssertCheckoutAvailableAsync(int number)
        {
            var tree = _trees[number];
            Assert.Equal(0, await LocalEvidenceOutput.RunAsync(tree.Checkout, "local-plan", tree.Git,
                (_, _) => Task.FromResult(LocalEvidenceOutput.RunOutcome.NoChanges), PathUnder(_root, "unused-output")));
        }

        internal async Task AssertCheckoutBlockedByMarkerAsync(int number)
        {
            var tree = _trees[number];
            await Assert.ThrowsAsync<InvalidOperationException>(() => LocalEvidenceOutput.RunAsync(
                tree.Checkout, "local", tree.Git,
                (_, _) => throw new Xunit.Sdk.XunitException("An uncertain checkout started production.")));
        }

        internal async Task AssertChildWritesAgainAsync(Process child)
        {
            var initial = File.Exists(Heartbeat) ? new FileInfo(Heartbeat).Length : 0;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!File.Exists(Heartbeat) || new FileInfo(Heartbeat).Length <= initial)
            {
                Assert.False(child.HasExited, "The producing child exited with its killed owner.");
                await Task.Delay(50, timeout.Token);
            }
        }

        internal void AssertTrace(int[] expected)
        {
            var entries = File.ReadAllLines(Trace).Select(line => JsonSerializer.Deserialize<TraceEntry>(line)
                ?? throw new InvalidDataException("Empty trace entry.")).ToArray();
            output.WriteLine("Controlled producer trace");
            foreach (var entry in entries) output.WriteLine(JsonSerializer.Serialize(entry));
            Assert.Equal(expected, entries.Where(entry => entry.Kind == "entered").Select(entry => entry.Number));
            var active = new Dictionary<int, Guid>();
            long previousTicket = 0;
            foreach (var entry in entries)
            {
                if (entry.Kind == "entered")
                {
                    Assert.True(entry.Ticket > previousTicket, "Grants must follow ticket order in this staged rehearsal.");
                    previousTicket = entry.Ticket;
                    Assert.InRange(entry.Slot, 1, 4);
                    Assert.True(active.TryAdd(entry.Slot, entry.Owner), "A slot was reused while its producer was active.");
                    Assert.InRange(active.Count, 1, 4);
                }
                else
                {
                    Assert.Equal("left", entry.Kind);
                    Assert.True(active.Remove(entry.Slot, out var owner));
                    Assert.Equal(owner, entry.Owner);
                }
            }

            Assert.Empty(active);
        }

        private void CompileProbe()
        {
            // Only the entry point is dynamic. Compile all worker logic with the tests so
            // changes to the real validator API are checked by the ordinary build.
            var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
            var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location);
            var references = paths.Where(path => Path.GetDirectoryName(path) == runtimeDirectory)
                .Append(typeof(LocalEvidenceQueueProcessTests).Assembly.Location)
                .Distinct(StringComparer.Ordinal).Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create("LocalQueueProbe",
                [CSharpSyntaxTree.ParseText(ProbeSource)], references,
                new CSharpCompilationOptions(OutputKind.ConsoleApplication));
            using var stream = File.Create(Probe);
            var result = compilation.Emit(stream);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
            File.WriteAllText(RuntimeConfig, JsonSerializer.Serialize(new
            {
                runtimeOptions = new
                {
                    tfm = "net10.0",
                    framework = new { name = "Microsoft.NETCore.App", version = Environment.Version.ToString() }
                }
            }));
        }

        public async ValueTask DisposeAsync()
        {
            // Signal the independent child even if an assertion failed before its PID was observed.
            await File.WriteAllTextAsync(ChildRelease, "stop");
            foreach (var worker in _workers) await worker.DisposeAsync();
            if (File.Exists(ChildReady))
            {
                var pid = int.Parse(await File.ReadAllTextAsync(ChildReady), System.Globalization.CultureInfo.InvariantCulture);
                Process? child = null;
                try { child = Process.GetProcessById(pid); }
                catch (ArgumentException) { output.WriteLine($"Child {pid} had already exited at teardown."); }
                if (child is not null)
                {
                    using (child) await WaitForChildExitAsync(child);
                }
            }

            foreach (var worker in _workers)
            {
                lock (worker.History)
                    foreach (var entry in worker.History) output.WriteLine(JsonSerializer.Serialize(entry));
            }

            NativeEvidenceTestDirectory.Delete(_root);
        }
    }

    private const string ProbeSource = """
        using System;
        using System.Runtime.CompilerServices;
        using System.Runtime.Loader;
        using System.Threading.Tasks;
        using ForgeTrust.AppSurface.Aspire.Tests;

        internal static class Probe
        {
            private static Task<int> Main()
            {
                var resolver = new AssemblyDependencyResolver(Environment.GetEnvironmentVariable("QUEUE_PROBE_TEST_ASSEMBLY"));
                AssemblyLoadContext.Default.Resolving += (context, name) =>
                {
                    var path = resolver.ResolveAssemblyToPath(name);
                    return path is null ? null : context.LoadFromAssemblyPath(path);
                };
                return RunAsync();
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static Task<int> RunAsync() => LocalEvidenceQueueProcessTests.QueueProbe.RunAsync();
        }
        """;

    /// <summary>Entry point used by the separate test processes for admission and child-lifetime trials.</summary>
    public static class QueueProbe
    {
        private static string Setting(string name) =>
            Environment.GetEnvironmentVariable("QUEUE_PROBE_" + name)
                ?? throw new InvalidOperationException("Missing probe setting " + name);

        /// <summary>Runs a controlled producer or its independent writer with no changes to the validator CLI.</summary>
        public static async Task<int> RunAsync()
        {
            var number = int.Parse(Setting("NUMBER"));
            if (Setting("MODE") == "child")
            {
                var slot = int.Parse(Setting("SLOT"));
                var owner = Guid.Parse(Setting("OWNER"));
                var ticket = long.Parse(Setting("TICKET"));
                File.WriteAllText(Setting("READY"), Environment.ProcessId.ToString());
                while (!File.Exists(Setting("RELEASE")))
                {
                    File.AppendAllText(Setting("HEARTBEAT"), ".");
                    await Task.Delay(100);
                }
                await TraceAsync("left", number, slot, owner, ticket);
                return 0;
            }

            ValidationConsole.Use(TextWriter.Null, TextWriter.Null);
            var signals = new ValidationProcessCancellation();
            using var termination = OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()
                ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, signals.HandleTermination) : null;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(signals.Token);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () =>
            {
                while (await System.Console.In.ReadLineAsync() is { } command)
                {
                    if (command == "cancel") { cancel.Cancel(); return; }
                    if (command == "release") { release.TrySetResult(); return; }
                }
                cancel.Cancel();
            });

            using var waiting = new WaitReporter(number);
            try
            {
                if (Setting("MODE") == "check-base")
                {
                    ValidationConsole.Use(waiting, System.Console.Error);
                    var workflow = new LocalEvidenceWorkflow(workflow: (_, _, _) =>
                        throw new InvalidOperationException("Stale validation reached a producer."));
                    try
                    {
                        await workflow.RunAsync(new LocalEvidenceRequest(false)
                        {
                            Base = "refs/heads/queue-base",
                            Repository = Setting("CHECKOUT"),
                            Policy = Setting("POLICY"),
                            ProducerGateName = Setting("QUEUE"),
                            ReadAvailableBytes = _ => long.MaxValue,
                            Scope = "coverage",
                        }, cancel.Token);
                    }
                    catch (InvalidOperationException error) when (error.Message.Contains("requested comparison moved", StringComparison.Ordinal))
                    {
                        Emit("stale", number, 0, Guid.Empty, 0, error.Message, waiting.Ticket);
                        return 0;
                    }
                    throw new InvalidOperationException("A changed comparison was accepted.");
                }
                return await LocalEvidenceOutput.RunAsync(Setting("CHECKOUT"), "local", Setting("GIT"),
                    async (_, state) =>
                    {
                        state.BeginPreparation();
                        var grant = await state.AdmitProducersAsync(Setting("QUEUE"),
                            [Setting("ROOT")], cancel.Token, waiting.WriteLine);
                        state.RecheckRetained();
                        state.BeginProduction(cancel.Token);
                        state.BeginHostExecution();
                        await TraceAsync("entered", number, grant.Slot, grant.Owner, grant.Ticket);
                        Emit("entered", number, grant.Slot, grant.Owner, 0, null, grant.Ticket);
                        if (Setting("MODE") == "with-child")
                        {
                            var start = new ProcessStartInfo(Environment.ProcessPath!)
                            {
                                UseShellExecute = false,
                                RedirectStandardInput = true,
                                RedirectStandardOutput = true,
                                RedirectStandardError = true,
                                CreateNoWindow = true
                            };
                            start.ArgumentList.Add("exec");
                            start.ArgumentList.Add("--runtimeconfig");
                            start.ArgumentList.Add(Setting("CONFIG"));
                            start.ArgumentList.Add(System.Reflection.Assembly.GetEntryAssembly()!.Location);
                            start.Environment["QUEUE_PROBE_MODE"] = "child";
                            start.Environment["QUEUE_PROBE_SLOT"] = grant.Slot.ToString();
                            start.Environment["QUEUE_PROBE_OWNER"] = grant.Owner.ToString();
                            start.Environment["QUEUE_PROBE_TICKET"] = grant.Ticket.ToString();
                            using var child = Process.Start(start) ?? throw new IOException("Could not start child.");
                            child.StandardInput.Close();
                            while (!File.Exists(Setting("READY")))
                            {
                                if (child.HasExited) throw new IOException("Child exited before readiness.");
                                await Task.Delay(30);
                            }
                            Emit("child", number, grant.Slot, grant.Owner, child.Id, null, grant.Ticket);
                            await release.Task;
                            File.WriteAllText(Setting("RELEASE"), "stop");
                            await child.WaitForExitAsync();
                        }
                        else
                        {
                            await release.Task;
                            await TraceAsync("left", number, grant.Slot, grant.Owner, grant.Ticket);
                        }
                        state.RecordHostCleanup(true);
                        Emit("left", number, grant.Slot, grant.Owner, 0, null, grant.Ticket);
                        return LocalEvidenceOutput.RunOutcome.NoChanges;
                    }, cancellationToken: cancel.Token, readAvailableBytes: _ => long.MaxValue);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                Emit("cancelled", number, 0, Guid.Empty, 0, null, waiting.Ticket);
                return 0;
            }
        }

        private sealed class WaitReporter(int number) : StringWriter
        {
            internal long Ticket { get; private set; }

            public override void WriteLine(string? value)
            {
                if (Ticket != 0 || value?.StartsWith("Waiting for local validation ticket ", StringComparison.Ordinal) != true)
                    return;
                var match = Regex.Match(value, @"ticket (\d+)");
                if (!match.Success) return;
                Ticket = long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                Emit("waiting", number, 0, Guid.Empty, 0, value, Ticket);
            }
        }

        private static void Emit(string kind, int number, int slot, Guid owner, int pid, string? message, long ticket)
        {
            lock (System.Console.Out)
            {
                System.Console.WriteLine(JsonSerializer.Serialize(new Event(kind, number, slot, owner, pid, message, ticket)));
                System.Console.Out.Flush();
            }
        }

        private static async Task TraceAsync(string kind, int number, int slot, Guid owner, long ticket)
        {
            var line = JsonSerializer.Serialize(new TraceEntry(kind, number, slot, owner, ticket));
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var file = new FileStream(Setting("TRACE"), FileMode.Open, FileAccess.Write, FileShare.None);
                    file.Seek(0, SeekOrigin.End);
                    using var writer = new StreamWriter(file);
                    writer.WriteLine(line);
                    return;
                }
                catch (IOException) when (attempt < 500) { await Task.Delay(20); }
            }
        }
    }
}
