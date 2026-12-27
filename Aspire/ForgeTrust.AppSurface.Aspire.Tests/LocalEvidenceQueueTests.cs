using System.Text.Json.Nodes;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Evidence.Validation.Commands;
using Microsoft.Extensions.Time.Testing;
using static ForgeTrust.AppSurface.Testing.TestPathUtils;
using Gate = ForgeTrust.AppSurface.Evidence.Validation.LocalEvidenceProducerGate;
using Store = ForgeTrust.AppSurface.Evidence.Validation.LocalEvidenceQueueStore;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class LocalEvidenceQueueTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("validator-queue-").FullName;
    private string Queue => PathUnder(_root, "queue");
    private string State => PathUnder(Queue, "queue.json");
    private string Binding => PathUnder(_root, "queue.identity");

    private Task<Gate.Reservation> Request(CancellationToken token = default, Func<string, long>? read = null,
        Action<string>? report = null, TimeProvider? clock = null, long bytes = LocalEvidenceDiskBudget.WarmBytes) =>
        Gate.AcquireAsync(Queue, [_root], token, read ?? (_ => long.MaxValue), clock, report ?? (_ => { }), bytes);

    [Theory]
    [InlineData(0, 7, 21)]
    [InlineData(1, 7, 35)]
    [InlineData(2, 7, 49)]
    [InlineData(3, 7, 63)]
    [InlineData(0, 15, 37)]
    [InlineData(1, 15, 67)]
    [InlineData(2, 15, 97)]
    [InlineData(3, 15, 127)]
    public async Task ExactBudget_AdmitsOnceAndOneByteBelowWaitsOnlyForLiveOwners(int occupied, int gibibytes, int halves)
    {
        var bytes = (long)gibibytes << 30;
        var threshold = halves * (1L << 29);
        Assert.Equal(threshold, LocalEvidenceDiskBudget.Headroom + (occupied + 1) * bytes);
        var active = new Stack<Gate.Reservation>();
        try
        {
            for (var i = 0; i < occupied; i++) active.Push(await Request(bytes: bytes));
            using (var edge = await Request(read: _ => threshold, bytes: bytes))
                Assert.Equal(occupied + 1, edge.Slot);

            if (occupied == 0)
            {
                var failure = await Assert.ThrowsAsync<IOException>(() => Request(read: _ => threshold - 1, bytes: bytes));
                Assert.Contains("Free space", failure.Message, StringComparison.Ordinal);
            }
            else
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var status = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var next = Request(timeout.Token, _ => threshold - 1, message => status.TrySetResult(message), bytes: bytes);
                Assert.Contains("Insufficient free space", await status.Task.WaitAsync(timeout.Token), StringComparison.Ordinal);
                Assert.False(next.IsCompleted);
                active.Pop().Dispose();
                using var admitted = await next;
                Assert.Equal(occupied, admitted.Slot);
            }
        }
        finally
        {
            foreach (var lease in active) lease.Dispose();
        }
        Assert.Empty(Directory.EnumerateDirectories(Queue));
    }

    [Fact]
    public async Task MixedReservations_HoldExactBytesThroughAbandonmentAndRelease()
    {
        const long threshold = 51L << 29; // Cold 15 + warm 7 + shared 3.5 GiB.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Request(bytes: 8L << 30));
        using var cold = await Request(bytes: 15L << 30);
        Assert.Equal(15L << 30, cold.ReservedBytes);
        using (var warm = await Request(read: _ => threshold))
            Assert.Equal(7L << 30, warm.ReservedBytes);
        var clock = new FakeTimeProvider();
        var waiting = Request(read: _ => threshold - 1, clock: clock);
        Assert.False(waiting.IsCompleted);
        var entries = JsonNode.Parse(await File.ReadAllTextAsync(State))!["Entries"]!.AsArray();
        Assert.Equal(15L << 30, entries[0]!["ReservedBytes"]!.GetValue<long>());
        Assert.Equal(0L, entries[1]!["ReservedBytes"]!.GetValue<long>());

        cold.Retain();
        cold.Dispose();
        clock.Advance(TimeSpan.FromSeconds(1));
        var error = await Assert.ThrowsAsync<IOException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("local-recover", error.Message, StringComparison.Ordinal);
        Gate.Recover(Queue, cold.Slot, cold.Owner);
        using var next = await Request(read: _ => threshold - 1);
        Assert.Equal(1, next.Slot);
    }

    [Fact]
    public async Task DrainedLegacyQueue_PreservesTheTicketCounterOnUpgrade()
    {
        using var first = await Request();
        first.Dispose();
        var snapshot = JsonNode.Parse(await File.ReadAllTextAsync(State))!;
        snapshot["Version"] = 1;
        await File.WriteAllTextAsync(State, snapshot.ToJsonString());

        using var next = await Request();
        Assert.Equal(first.Ticket + 1, next.Ticket);
        Assert.Equal(2, JsonNode.Parse(await File.ReadAllTextAsync(State))!["Version"]!.GetValue<int>());
    }

    [Fact]
    public async Task SimultaneousFirstArrivals_CannotSpendTheSameWarmAllowance()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, 2).Select(async _ =>
        {
            await signal.Task;
            return await Request(timeout.Token, _ => 21L << 29, reason =>
            {
                if (reason.Contains("Insufficient free space", StringComparison.Ordinal))
                    waiting.TrySetResult();
            });
        }).ToArray();
        signal.SetResult();
        var first = await Task.WhenAny(requests).WaitAsync(timeout.Token);
        using var active = await first;
        var second = requests.Single(t => t != first);
        await Task.WhenAny(waiting.Task, second).WaitAsync(timeout.Token);
        Assert.False(second.IsCompleted);
        active.Dispose();
        using var next = await second;
        Assert.Equal(active.Ticket + 1, next.Ticket);
        Assert.NotEqual(active.Owner, next.Owner);
    }

    [Fact]
    public async Task CancelledJustAfterGrant_ReleasesWithoutLaunching()
    {
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Request(cancel.Token, _ =>
            {
                cancel.Cancel();
                return long.MaxValue;
            }));
        using var next = await Request();
        Assert.Equal(1, next.Slot);
        Assert.Single(Directory.EnumerateDirectories(Queue));
    }

    [Fact]
    public async Task BadVolumeAfterLowReading_FailsWithoutWaitingOrTouchingOtherGrants()
    {
        using var live = await Request();
        var mount = PathUnder(_root, "other");
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            Gate.AcquireAsync(Queue, [_root, mount], default, path => path == mount ? -1 : 0));
        Assert.Contains(mount, failure.Message, StringComparison.Ordinal);
        using var next = await Request();
        Assert.NotEqual(live.Slot, next.Slot);
    }

    [Fact]
    public async Task UnreadableVolume_RejectsFifthArrivalImmediately()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var first = await Request();
        using var second = await Request();
        using var third = await Request();
        using var fourth = await Request();
        var error = await Assert.ThrowsAsync<IOException>(() => Request(timeout.Token, _ => -1));
        Assert.Contains("Cannot determine free space", error.Message, StringComparison.Ordinal);
        Assert.Equal(4, Directory.GetDirectories(Queue).Length);
    }

    [Fact]
    public async Task ChangingFreeBytes_UpdatesOnlyOnHeartbeatOrChangedDemand()
    {
        var clock = new FakeTimeProvider();
        using var one = await Request();
        using var two = await Request();
        var free = 100L;
        var messages = new List<string>();
        var waiting = Request(read: _ => free, report: messages.Add, clock: clock);
        Assert.Contains("100 bytes", Assert.Single(messages), StringComparison.Ordinal);
        for (var i = 1; i < 60; i++)
        {
            free++;
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Single(messages);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, messages.Count);
        Assert.Contains("159 bytes", messages[^1], StringComparison.Ordinal);
        two.Dispose();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(3, messages.Count);
        Assert.Contains("1/4 reserved", messages[^1], StringComparison.Ordinal);
        free = long.MaxValue;
        clock.Advance(TimeSpan.FromSeconds(1));
        using var admitted = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, admitted.Slot);
    }

    [Fact]
    public async Task Wait_ReportsHeartbeatAndCancellationRemovesOnlyItsTicket()
    {
        var clock = new FakeTimeProvider();
        using var live = await Request();
        using var cancel = new CancellationTokenSource();
        var messages = new List<string>();
        var pending = Request(cancel.Token, _ => 0, messages.Add, clock);
        Assert.Single(messages);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(2, messages.Count);
        Assert.Contains("00:01:01", messages[1], StringComparison.Ordinal);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(3, messages.Count);
        Assert.Contains("1.00:01:01", messages[2], StringComparison.Ordinal);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        using var next = await Request();
        Assert.Equal(3, next.Ticket);
        Assert.NotEqual(live.Slot, next.Slot);
    }

    [Fact]
    public async Task UncertainReservations_BudgetAndRecoveryRequireTheExactDeadOwner()
    {
        var uncertain = new List<Gate.Reservation>();
        for (var i = 0; i < Gate.Capacity; i++)
        {
            using var held = await Request();
            Assert.Throws<IOException>(() => Gate.Recover(Queue, held.Slot, held.Owner));
            held.Retain();
            uncertain.Add(held);
        }
        var first = uncertain.First();
        var failure = await Assert.ThrowsAsync<IOException>(() => Request());
        foreach (var held in uncertain)
            Assert.Contains($"local-recover --slot {held.Slot} --owner {held.Owner:N}", failure.Message, StringComparison.Ordinal);
        Assert.Throws<IOException>(() => Gate.Recover(Queue, first.Slot, Guid.NewGuid()));
        Gate.Recover(Queue, first.Slot, first.Owner);
        var below = await Assert.ThrowsAsync<IOException>(() => Request(read: _ => (63L << 29) - 1));
        Assert.Contains("local-recover", below.Message, StringComparison.Ordinal);
        using var next = await Request();
        Assert.Equal(first.Slot, next.Slot);
        Assert.Throws<IOException>(() => Gate.Recover(Queue, first.Slot, first.Owner));
        foreach (var held in uncertain.Skip(1))
            Gate.Recover(Queue, held.Slot, held.Owner);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("old-active")]
    [InlineData("missing-bytes")]
    [InlineData("invalid-bytes")]
    [InlineData("charged-waiter")]
    [InlineData("slot")]
    [InlineData("duplicate")]
    [InlineData("ticket")]
    [InlineData("root")]
    [InlineData("missing")]
    [InlineData("partial")]
    [InlineData("empty")]
    [InlineData("oversized")]
    [InlineData("null")]
    [InlineData("absent-entries")]
    [InlineData("no-owner")]
    [InlineData("no-lease")]
    [InlineData("bad-lease")]
    [InlineData("lower-slot")]
    [InlineData("uncertain-waiter")]
    [InlineData("reversed")]
    [InlineData("duplicate-slot")]
    [InlineData("null-ticket")]
    [InlineData("exhausted")]
    public async Task InconsistentState_NeverStartsAParallelQueue(string fault)
    {
        using (var active = await Request()) active.Retain();
        var json = JsonNode.Parse(await File.ReadAllTextAsync(State))!;
        var entries = json["Entries"]!.AsArray();
        switch (fault)
        {
            case "old-active": json["Version"] = 1; break;
            case "missing-bytes": entries[0]!.AsObject().Remove("ReservedBytes"); break;
            case "invalid-bytes": entries[0]!["ReservedBytes"] = 8L << 30; break;
            case "charged-waiter":
                entries[0]!["Slot"] = 0;
                entries[0]!["Uncertain"] = false;
                break;
            case "version": json["Version"] = 88; break;
            case "slot": entries[0]!["Slot"] = 5; break;
            case "duplicate": entries.Add(entries[0]!.DeepClone()); break;
            case "ticket": json["NextTicket"] = 1; break;
            case "root": json["Root"] = "substitute"; break;
            case "absent-entries": json["Entries"] = null; break;
            case "no-owner": entries[0]!["Owner"] = Guid.Empty; break;
            case "no-lease": entries[0]!["LeaseIdentity"] = ""; break;
            case "bad-lease":
                entries[0]!["LeaseIdentity"] = "substitute";
                entries[0]!["Uncertain"] = false;
                break;
            case "lower-slot": entries[0]!["Slot"] = -1; break;
            case "uncertain-waiter":
                entries[0]!["Slot"] = 0;
                entries[0]!["ReservedBytes"] = 0;
                break;
            case "reversed":
            case "duplicate-slot":
                var second = entries[0]!.DeepClone();
                second["Owner"] = Guid.NewGuid();
                second["Ticket"] = 2;
                entries.Add(second);
                json["NextTicket"] = 3;
                if (fault == "reversed")
                {
                    entries[0]!["Slot"] = 0;
                    entries[0]!["Uncertain"] = false;
                    entries[0]!["ReservedBytes"] = 0;
                }
                break;
            case "null-ticket": entries[0] = null; break;
            case "exhausted": json["NextTicket"] = long.MaxValue; break;
        }
        if (fault == "missing") File.Delete(State);
        else await File.WriteAllTextAsync(State, fault switch
        {
            "partial" => "{",
            "empty" => "",
            "null" => "null",
            "oversized" => new string(' ', 4 * 1024 * 1024 + 1),
            _ => json.ToJsonString(),
        });
        var before = File.Exists(State) ? await File.ReadAllTextAsync(State) : null;
        await Assert.ThrowsAsync<IOException>(() => Request());
        Assert.Equal(before, File.Exists(State) ? await File.ReadAllTextAsync(State) : null);
        Assert.Single(Directory.EnumerateDirectories(Queue));
    }

    [Fact]
    public async Task QueueWithExposedPermissions_IsNotRepairedOrReinitialized()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Queue);
        File.SetUnixFileMode(Queue, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
        await Assert.ThrowsAsync<IOException>(() => Request());
        Assert.True(File.GetUnixFileMode(Queue).HasFlag(UnixFileMode.GroupRead));
        Assert.Empty(Directory.GetFileSystemEntries(Queue));
    }

    [Fact]
    public async Task OpenSlot_DoesNotLetANewerTicketPassALiveDiskWaiter()
    {
        using var active = await Request();
        var firstClock = new FakeTimeProvider();
        var secondClock = new FakeTimeProvider();
        var available = LocalEvidenceDiskBudget.Headroom + LocalEvidenceDiskBudget.WarmBytes;
        var first = Request(read: _ => available, clock: firstClock);
        Assert.False(first.IsCompleted);
        var messages = new List<string>();
        var second = Request(report: messages.Add, clock: secondClock);
        Assert.False(second.IsCompleted);
        Assert.Contains("position 2", Assert.Single(messages), StringComparison.Ordinal);
        available = long.MaxValue;
        secondClock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(second.IsCompleted);
        firstClock.Advance(TimeSpan.FromSeconds(1));
        using var earlier = await first.WaitAsync(TimeSpan.FromSeconds(5));
        secondClock.Advance(TimeSpan.FromSeconds(1));
        using var later = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, earlier.Slot);
        Assert.Equal(3, later.Slot);
        Assert.True(earlier.Ticket < later.Ticket);
    }

    [Fact]
    public async Task SaturatedQueue_UsesTheFirstReleasedSlotAndReportsCapacity()
    {
        using var one = await Request();
        using var two = await Request();
        using var three = await Request();
        using var four = await Request();
        var messages = new List<string>();
        var clock = new FakeTimeProvider();
        var fifth = Request(report: messages.Add, clock: clock);
        Assert.Contains("4/4 reserved, position 1", Assert.Single(messages), StringComparison.Ordinal);
        three.Dispose();
        clock.Advance(TimeSpan.FromSeconds(1));
        using var granted = await fifth.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(three.Slot, granted.Slot);
    }

    [Fact]
    public void ReopenedDirectory_WithAChangedIdentityReleasesTheWrongLockImmediately()
    {
        using var store = Store.Open(Queue, create: true);
        Assert.Throws<IOException>(() => Store.TryLock(Queue, "previous-queue"));
        using var change = store.TryBegin();
        Assert.NotNull(change);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Retirement_NeverDeletesReplacedLeaseDirectories(bool substitute)
    {
        using var store = Store.Open(Queue, create: true);
        using var transaction = store.TryBegin();
        Assert.NotNull(transaction);
        var ticket = transaction.Enqueue();
        ticket.Lease.Dispose();
        transaction.Commit();
        var name = PathUnder(Queue, ticket.Entry.LeaseName);
        Directory.Move(name, PathUnder(_root, "moved"));
        if (substitute) Directory.CreateDirectory(name);
        Assert.Throws<IOException>(() => transaction.ObserveOwners(Guid.Empty));
        transaction.Remove(ticket.Entry);
        transaction.Commit();
        Assert.Equal(substitute, Directory.Exists(name));
    }

    [Fact]
    public void RecoveryArguments_AllowBothEndSlotsAndTheExactReportedOwner()
    {
        var slots = new RecoverySlotConverter();
        Assert.Equal(1, slots.Convert("1"));
        Assert.Equal(4, slots.Convert("4"));
        Assert.Throws<CliFx.CommandException>(() => slots.Convert("unknown"));
        var owner = Guid.NewGuid();
        Assert.Equal(owner, new RecoveryOwnerConverter().Convert(owner.ToString("N")));
        Assert.Throws<CliFx.CommandException>(() => new RecoveryOwnerConverter().Convert(Guid.Empty.ToString("N")));
    }

    [Fact]
    public async Task RecoveryCommand_RepairsExactlyOneDeadOwnerAndReportsTheSlot()
    {
        using var lease = await Request();
        lease.Retain();
        lease.Dispose();
        var invocation = new EvidenceValidationInvocation(default);
        using var console = new FakeInMemoryConsole();
        var command = new LocalRecoverCommand(invocation)
        {
            ProducerGateName = Queue,
            Slot = lease.Slot,
            Owner = lease.Owner,
        };
        await command.ExecuteAsync(console);
        Assert.Equal(0, invocation.ExitCode);
        Assert.Contains($"Released slot {lease.Slot} for {lease.Owner:N}", console.ReadOutputString(), StringComparison.Ordinal);
        using var next = await Request();
        Assert.Equal(lease.Slot, next.Slot);
        await command.ExecuteAsync(console);
        Assert.Equal(1, invocation.ExitCode);
        Assert.Single(Directory.GetDirectories(Queue));
    }

    [Fact]
    public async Task MovedCoordinator_DoesNotOpenASecondQueue()
    {
        using var owner = await Request();
        // Windows keeps the live directory open without rename sharing.
        if (OperatingSystem.IsWindows())
        {
            owner.Retain();
            owner.Dispose();
        }
        var moved = PathUnder(_root, "moved");
        var bytes = await File.ReadAllBytesAsync(State);
        Directory.Move(Queue, moved);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => Request());
            Assert.False(Directory.Exists(Queue));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(PathUnder(moved, "queue.json")));
        }
        finally
        {
            Directory.Move(moved, Queue);
        }
        if (OperatingSystem.IsWindows()) Gate.Recover(Queue, owner.Slot, owner.Owner);
    }

    [Theory]
    [InlineData("\"foreign\"")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("oversized")]
    public async Task ChangedCoordinatorBinding_RefusesAnotherGrantAndPreservesState(string value)
    {
        using var active = await Request();
        var original = await File.ReadAllBytesAsync(Binding);
        var state = await File.ReadAllBytesAsync(State);
        try
        {
            await File.WriteAllTextAsync(Binding, value == "oversized" ? new string(' ', 1025) : value);
            await Assert.ThrowsAsync<IOException>(() => Request());
            Assert.Equal(state, await File.ReadAllBytesAsync(State));
        }
        finally
        {
            await File.WriteAllBytesAsync(Binding, original);
        }
    }

    [Fact]
    public async Task ChangedRootIdentity_RefusesEvenAnEmptyQueueWithoutRebindingIt()
    {
        using (var first = await Request()) Assert.Equal(1, first.Slot);
        var state = JsonNode.Parse(await File.ReadAllTextAsync(State))!;
        const string previous = "previous volume";
        state["Root"] = previous;
        await File.WriteAllTextAsync(State, state.ToJsonString());
        await File.WriteAllTextAsync(Binding, JsonValue.Create(previous).ToJsonString());
        var snapshot = await File.ReadAllBytesAsync(State);
        var identity = await File.ReadAllBytesAsync(Binding);

        var error = await Assert.ThrowsAsync<IOException>(() => Request());

        Assert.Contains("saved queue identity", error.Message, StringComparison.Ordinal);
        Assert.Contains("Recover damaged queue storage", error.Message, StringComparison.Ordinal);
        Assert.Equal(snapshot, await File.ReadAllBytesAsync(State));
        Assert.Equal(identity, await File.ReadAllBytesAsync(Binding));
        Assert.Empty(Directory.GetDirectories(Queue));
    }

    [Fact]
    public async Task RecoveryCannotCreateAMissingCoordinatorBinding()
    {
        using var active = await Request();
        active.Retain();
        active.Dispose();
        File.Move(Binding, PathUnder(_root, "saved-identity"));
        Assert.Throws<IOException>(() => Gate.Recover(Queue, active.Slot, active.Owner));
        Assert.False(File.Exists(Binding));
    }

    [Fact]
    public async Task UnsafeRootOrMissingCoordinator_CannotCreateAReplacement()
    {
        await Assert.ThrowsAsync<IOException>(() => Gate.AcquireAsync("relative", [_root], default));
        await Assert.ThrowsAsync<IOException>(() => Gate.AcquireAsync(PathUnder(_root, "missing", "queue"), [_root], default));
        Assert.Throws<IOException>(() => Gate.Recover(Queue, 1, Guid.NewGuid()));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
        using var owner = await Request();
        Assert.Throws<IOException>(() => Gate.Recover(Queue, 0, owner.Owner));
        Assert.ThrowsAny<ArgumentException>(() => Store.Open(Path.GetPathRoot(_root)!, create: false));
    }

    [Fact]
    public async Task BusyCoordinator_ReportsProgressAndTimesOutSettlementWithoutDroppingAnOwner()
    {
        using var active = await Request();
        using var store = Store.Open(Queue, create: false);
        var clock = new FakeTimeProvider();
        var progress = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<Gate.Reservation> next;
        using (var transaction = store.TryBegin())
        {
            Assert.NotNull(transaction);
            next = Request(clock: clock, report: message => progress.TrySetResult(message));
            Assert.False(next.IsCompleted);
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Contains("coordinator busy", await progress.Task.WaitAsync(TimeSpan.FromSeconds(5)), StringComparison.Ordinal);
            Assert.Throws<IOException>(() => Gate.BeginSettlement(store, timeoutMilliseconds: 40));
            Assert.Equal(active.Owner, Assert.Single(transaction.Entries).Owner);
        }
        clock.Advance(TimeSpan.FromSeconds(1));
        using var admitted = await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(active.Slot, admitted.Slot);
    }

    [Fact]
    public async Task ChangedBindingDuringRelease_PreservesTheSpecificRefusalAndOwner()
    {
        using var active = await Request();
        var original = await File.ReadAllBytesAsync(Binding);
        using var diagnostic = new StringWriter();
        ValidationConsole.Use(TextWriter.Null, diagnostic);
        await File.WriteAllTextAsync(Binding, "\"foreign\"");

        var error = Assert.Throws<IOException>(active.Dispose);

        Assert.Contains("saved queue identity", error.Message, StringComparison.Ordinal);
        Assert.Contains($"slot {active.Slot}, owner {active.Owner:N}", diagnostic.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Cannot safely use", diagnostic.ToString(), StringComparison.Ordinal);
        await File.WriteAllBytesAsync(Binding, original);
        Gate.Recover(Queue, active.Slot, active.Owner);
        Assert.Empty(Directory.GetDirectories(Queue));
    }

    [Fact]
    public async Task ChangedQueueDuringWithdrawalOrRelease_PreservesTheLastConfirmedGrant()
    {
        using var active = await Request();
        using var cancel = new CancellationTokenSource();
        using var diagnostic = new StringWriter();
        ValidationConsole.Use(TextWriter.Null, diagnostic);
        var pending = Request(cancel.Token, read: _ => 0);
        Assert.False(pending.IsCompleted);
        var confirmed = await File.ReadAllBytesAsync(State);
        await File.WriteAllTextAsync(State, "{");
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Contains("Could not withdraw", diagnostic.ToString(), StringComparison.Ordinal);
        Assert.Throws<IOException>(active.Dispose);
        Assert.Contains($"slot {active.Slot}, owner {active.Owner:N}", diagnostic.ToString(), StringComparison.Ordinal);
        Assert.Throws<IOException>(() => Gate.Recover(Queue, active.Slot, active.Owner));
        Assert.Equal("{", await File.ReadAllTextAsync(State));

        // Return the interrupted test fixture to its last committed state. The owner lease
        // is now gone, but only exact recovery may release the occupied reservation.
        await File.WriteAllBytesAsync(State, confirmed);
        using var other = await Request();
        Assert.NotEqual(active.Slot, other.Slot);
        Gate.Recover(Queue, active.Slot, active.Owner);
        Assert.Single(Directory.GetDirectories(Queue));
    }

    [Fact]
    public async Task LostWaitingTicket_RefusesLaunchWithoutRemovingOtherGrants()
    {
        using var active = await Request();
        var clock = new FakeTimeProvider();
        var next = Request(read: _ => 0, clock: clock);
        Assert.False(next.IsCompleted);
        var state = JsonNode.Parse(await File.ReadAllTextAsync(State))!;
        state["Entries"]!.AsArray().RemoveAt(1);
        await File.WriteAllTextAsync(State, state.ToJsonString());
        clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<IOException>(() => next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(Directory.GetDirectories(Queue));
        using var admitted = await Request();
        Assert.Equal(3, admitted.Ticket);
        Assert.NotEqual(active.Slot, admitted.Slot);
    }

    [Fact]
    public void Transaction_RejectsOutOfTurnAndStaleTransitions()
    {
        using var store = Store.Open(Queue, create: true);
        using var transaction = store.TryBegin();
        Assert.NotNull(transaction);
        var first = transaction.Enqueue();
        using var one = first.Lease;
        var second = transaction.Enqueue();
        using var two = second.Lease;
        Assert.Throws<IOException>(() => transaction.Grant(second.Entry, LocalEvidenceDiskBudget.ColdBytes));
        Assert.Throws<IOException>(() => transaction.MarkUncertain(first.Entry));
        Assert.Throws<IOException>(() => transaction.DiscardUnpublished(first.Entry, one));
        Assert.Throws<IOException>(() => transaction.Grant(first.Entry, 0));
        var granted = transaction.Grant(first.Entry, LocalEvidenceDiskBudget.ColdBytes);
        Assert.Throws<IOException>(() => transaction.Remove(first.Entry));
        transaction.Remove(granted, one);
        Assert.Throws<IOException>(() => transaction.MarkUncertain(granted));
        transaction.Remove(second.Entry, two);
        one.VerifyBinding();
        two.VerifyBinding();
        transaction.Commit();
        Assert.Throws<ObjectDisposedException>(one.VerifyBinding);
        Assert.Throws<ObjectDisposedException>(two.VerifyBinding);
        Assert.Empty(Directory.GetDirectories(Queue));
    }

    [Fact]
    public void DiscardUnpublished_ClosesTheAbortedTicketBeforeRemovingItsDirectory()
    {
        using var store = Store.Open(Queue, create: true);
        using var first = store.TryBegin();
        Assert.NotNull(first);
        var ticket = first.Enqueue();
        using var owner = ticket.Lease;
        first.Dispose();

        using var retry = store.TryBegin();
        Assert.NotNull(retry);
        Assert.Empty(retry.Entries);
        owner.VerifyBinding();
        retry.DiscardUnpublished(ticket.Entry, owner);
        Assert.Throws<ObjectDisposedException>(owner.VerifyBinding);
        Assert.Empty(Directory.GetDirectories(Queue));
    }

    [Fact]
    public async Task RetirementFailure_DoesNotRollBackTheCommittedReleaseOrDeleteUnexpectedChildren()
    {
        using var owner = await Request();
        var directory = Assert.Single(Directory.GetDirectories(Queue));
        using var diagnostic = new StringWriter();
        ValidationConsole.Use(TextWriter.Null, diagnostic);
        // Metadata removal is strictly bounded to the native lock and its containing directory.
        for (var i = 0; i < 4; i++) File.WriteAllText(PathUnder(directory, $"unexpected-{i}"), "foreign");
        owner.Dispose();
        Assert.Contains("could not be removed", diagnostic.ToString(), StringComparison.Ordinal);
        Assert.True(Directory.Exists(directory));
        using var next = await Request();
        Assert.Equal(owner.Slot, next.Slot);
    }

    [Fact]
    public async Task RecoveryCommand_RejectsMissingOutOfRangeAndMalformedOptions()
    {
        Assert.Equal(0, await EvidenceValidationCliApp.RunAsync(["local-recover", "--help"], default));
        Assert.Equal(2, await EvidenceValidationCliApp.RunAsync(["local-recover"], default));
        Assert.Equal(2, await EvidenceValidationCliApp.RunAsync(["local-recover", "--slot", "5", "--owner", Guid.NewGuid().ToString("N")], default));
        Assert.Equal(2, await EvidenceValidationCliApp.RunAsync(["local-recover", "--slot", "0", "--owner", Guid.NewGuid().ToString("N")], default));
        Assert.Equal(2, await EvidenceValidationCliApp.RunAsync(["local-recover", "--slot", "1", "--owner", "broken"], default));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
