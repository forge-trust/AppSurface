using System.Globalization;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Coverage;
using Entry = ForgeTrust.AppSurface.Evidence.Validation.LocalEvidenceQueueStore.Entry;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Admits at most four local producers in durable ticket order across cooperating worktrees.</summary>
/// <remarks>
/// After the worktree lock and successful preflight, the caller takes a ticket. Each short transaction
/// grants only the oldest live ticket when both disk and capacity fit. A lease covers waits and execution.
/// Waiting never holds the machine lock or spends the producer timeout. Never infer settlement from PID or age.
/// </remarks>
internal static class LocalEvidenceProducerGate
{
    /// <summary>Maximum combined number of live and uncertain reservations on the host.</summary>
    internal const int Capacity = 4;

    /// <summary>Gets the single coordinator root across temporary roots, sessions, checkouts and queue versions.</summary>
    internal static string MachineName => PathUtils.PathUnder(
        OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            : OperatingSystem.IsMacOS() ? "/Users/Shared" : "/var/tmp", "ForgeTrust.AppSurface.LocalEvidence");

    /// <summary>Waits for a fresh local producer grant. The caller must retain it through publication and cleanup.</summary>
    /// <param name="name">Protected queue directory. Tests use their own private roots.</param>
    /// <param name="volumes">All required paths to probe under the admission lock.</param>
    /// <param name="cancellationToken">Cancellation before or during the wait removes only this ticket.</param>
    /// <param name="readAvailableBytes">Optional injected free-space observation, in bytes.</param>
    /// <param name="timeProvider">Clock for elapsed time and cancellable delays.</param>
    /// <param name="report">Optional status sink, invoked outside the shared lock.</param>
    /// <param name="reservedBytes">Estimated worktree demand, defaulting to the cold allowance.</param>
    internal static async Task<Reservation> AcquireAsync(string name, IReadOnlyList<string> volumes,
        CancellationToken cancellationToken, Func<string, long>? readAvailableBytes = null,
        TimeProvider? timeProvider = null, Action<string>? report = null, long reservedBytes = LocalEvidenceDiskBudget.ColdBytes)
    {
        if (!LocalEvidenceDiskBudget.IsValidReservation(reservedBytes))
            throw new ArgumentOutOfRangeException(nameof(reservedBytes));
        var budget = new LocalEvidenceDiskBudget(volumes, reservedBytes);
        var clock = timeProvider ?? TimeProvider.System;
        var start = clock.GetTimestamp();
        var lastReport = start;
        (string Status, string? Location, long? Required)? prior = null;
        report ??= RepositoryEvidenceOutputMessages.AnnounceBestEffort;
        cancellationToken.ThrowIfCancellationRequested();
        var store = Open(name, create: true);
        CoverageArtifactOperationLease? owner = null;
        Entry? entry = null;
        var transferred = false;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (reason, busy) = TryAdmit();

                var now = clock.GetTimestamp();
                var duration = clock.GetElapsedTime(start, now);
                var elapsed = duration.ToString(duration.Days > 0 ? @"d\.hh\:mm\:ss" : @"hh\:mm\:ss", CultureInfo.InvariantCulture);
                if (reason is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    report($"Admitted local validation ticket {entry!.Ticket}, slot {entry.Slot}, owner {entry.Owner:N}. " +
                        $"Reserved {entry.ReservedBytes >> 30} GiB. Waited {elapsed}.");
                    var reservation = new Reservation(store, owner!, entry, budget);
                    transferred = true;
                    return reservation;
                }

                if ((!busy && reason.Key != prior) || clock.GetElapsedTime(lastReport, now) >= TimeSpan.FromMinutes(1))
                {
                    report($"Waiting for local validation{(entry is null ? "" : $" ticket {entry.Ticket}")}: {reason}. Elapsed {elapsed}.");
                    prior = reason.Key;
                    lastReport = now;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(busy ? 30 : 500), clock, cancellationToken);
            }
        }
        catch (Exception error) when (IsUnreportedStorageFailure(error))
        {
            throw QueueFailure(name, error);
        }
        finally
        {
            if (!transferred)
            {
                try
                {
                    if (entry is not null && owner is not null)
                        Withdraw(store, entry, owner);
                }
                finally
                {
                    owner?.Dispose();
                    store.Dispose();
                }
            }
        }

        // Keep the entire locked transaction synchronous. Delays and status callbacks run after disposal.
        (WaitStatus? Reason, bool Busy) TryAdmit()
        {
            using var change = store.TryBegin();
            if (change is null) return (new("coordinator busy"), true);

            change.ObserveOwners(entry?.Owner ?? Guid.Empty);
            var joining = entry is null;
            if (entry is null)
                (entry, owner) = change.Enqueue();
            else if (!change.Entries.Contains(entry))
                throw new IOException("The waiting ticket disappeared.");

            owner!.VerifyBinding();
            cancellationToken.ThrowIfCancellationRequested();
            var reason = WaitReason(change.Entries, entry, budget, readAvailableBytes, joining);
            if (reason is null) entry = change.Grant(entry, budget.ReservedBytes);
            change.Commit();
            return (reason, false);
        }
    }

    private sealed record WaitStatus(string Status, LocalEvidenceDiskBudget.Deficit? Space = null)
    {
        // Free bytes fluctuate on nearly every poll. Include the latest reading only on a change or heartbeat.
        internal (string, string?, long?) Key => (Status, Space?.Location, Space?.Required);
        public override string ToString() => Space is null ? Status : $"{Status}. {Space}";
    }

    private static WaitStatus? WaitReason(IReadOnlyList<Entry> entries, Entry entry, LocalEvidenceDiskBudget budget,
        Func<string, long>? readAvailableBytes, bool joining)
    {
        var occupied = entries.Count(e => e.Slot != 0);
        var uncertain = entries.Where(e => e.Uncertain).ToArray();
        var position = entries.Count(e => e.Slot == 0 && e.Ticket <= entry.Ticket);
        var status = $"{occupied}/{Capacity} reserved, position {position}";
        // An unreadable volume is a terminal error even at saturation. Probe once on entry,
        // then leave repeated disk checks to the head waiter with a free slot.
        if (joining && (occupied == Capacity || position != 1))
            _ = LocalEvidenceDiskBudget.Shortage(budget.Volumes, budget.ReservedBytes, readAvailableBytes);
        if (occupied < Capacity && position != 1) return new(status);

        var shortage = occupied == Capacity ? null :
            LocalEvidenceDiskBudget.Shortage(budget.Volumes, budget.ReservedBytes + entries.Sum(e => e.ReservedBytes), readAvailableBytes);
        if (occupied < Capacity && shortage is null) return null;
        if (occupied > uncertain.Length)
            return new(status, shortage);

        if (uncertain.Length != 0)
            throw RepositoryEvidenceOutputMessages.ReportRefusal($"{shortage} Unresolved local validation reservations. " +
                "Confirm the exact run and all children have stopped before using " +
                string.Join(" or ", uncertain.Select(e => e.Recovery)) + ".");
        throw RepositoryEvidenceOutputMessages.ReportRefusal(
            $"{shortage} Free space and retry. Use task evidence:plan to inspect retained workspaces.");
    }

    private static LocalEvidenceQueueStore Open(string name, bool create)
    {
        try { return LocalEvidenceQueueStore.Open(name, create); }
        catch (Exception error) when (IsUnreportedStorageFailure(error)) { throw QueueFailure(name, error); }
    }

    private static bool IsUnreportedStorageFailure(Exception error) =>
        IsStorageFailure(error) && !RepositoryEvidenceOutputMessages.IsReportedRefusal(error);

    private static bool IsStorageFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException
            or JsonException or OverflowException or NotSupportedException;

    private static IOException QueueFailure(string name, Exception cause) =>
        RepositoryEvidenceOutputMessages.ReportRefusal($"Cannot safely use the local validation queue at '{name}'. Check permissions, " +
            "queue format and storage. Preserve all reservations. See 'Recover damaged queue storage' in " +
            "tools/ForgeTrust.AppSurface.Evidence.Validation/README.md.", cause);

    /// <summary>Waits briefly for a concurrent writer before settling a grant. A timeout leaves its durable state intact.</summary>
    /// <param name="store">Open queue whose state must be locked.</param>
    /// <param name="timeoutMilliseconds">Maximum wait for a short commit. Defaults to ten seconds.</param>
    internal static LocalEvidenceQueueStore.Transaction BeginSettlement(LocalEvidenceQueueStore store, int timeoutMilliseconds = 10_000)
    {
        // A short state commit may overlap a release. Never sleep with the shared lock held.
        var deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (true)
        {
            if (store.TryBegin() is { } change) return change;
            if (Environment.TickCount64 >= deadline) throw new IOException("Validation queue lock unavailable during settlement.");
            Thread.Sleep(20);
        }
    }

    private static void Withdraw(LocalEvidenceQueueStore store, Entry entry, CoverageArtifactOperationLease owner)
    {
        try
        {
            using var change = BeginSettlement(store);
            owner.VerifyBinding();
            var match = change.Entries.SingleOrDefault(e => e.Owner == entry.Owner && e.Ticket == entry.Ticket);
            if (match is null)
            {
                change.DiscardUnpublished(entry, owner);
                return;
            }
            change.Remove(match, owner);
            change.Commit();
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            RepositoryEvidenceOutputMessages.ReportFileFailure(
                $"Could not withdraw validation ticket {entry.Ticket}, owner {entry.Owner:N}. Inspect the queue before retrying.");
        }
    }

    /// <summary>Recovers only an abandoned, operator-verified reservation. No worktree files are modified.</summary>
    /// <param name="name">Queue directory used by the original run.</param>
    /// <param name="slot">One-based slot number.</param>
    /// <param name="owner">Unique run ID from the diagnostic. The operator must first verify child exit.</param>
    internal static void Recover(string name, int slot, Guid owner)
    {
        using var store = Open(name, create: false);
        try
        {
            using var change = BeginSettlement(store);
            change.Recover(slot, owner);
            change.Commit();
        }
        catch (Exception error) when (IsUnreportedStorageFailure(error))
        {
            throw QueueFailure(name, error);
        }
    }

    /// <summary>Owns a durable grant. Call Retain before disposal when any child or host failed to confirm cleanup.</summary>
    internal sealed class Reservation(LocalEvidenceQueueStore store, CoverageArtifactOperationLease lease, Entry entry,
        LocalEvidenceDiskBudget budget) : IDisposable
    {
        private bool _retain;
        private int _disposed;

        /// <summary>Gets the one-based physical slot.</summary>
        internal int Slot => entry.Slot;
        /// <summary>Gets the unique ID required for operator recovery.</summary>
        internal Guid Owner => entry.Owner;
        /// <summary>Gets the FIFO ticket number, independent of the reused slot.</summary>
        internal long Ticket => entry.Ticket;
        /// <summary>Gets the admitted locations and allowance to recheck before the host starts.</summary>
        internal LocalEvidenceDiskBudget Budget { get; } = budget;
        /// <summary>Gets the disk allowance granted to this run, excluding shared headroom.</summary>
        internal long ReservedBytes => Budget.ReservedBytes;

        /// <summary>Irreversibly marks this grant for manual settlement on disposal.</summary>
        internal void Retain() => _retain = true;

        /// <summary>Commits the release or retained reservation before closing the native owner lease.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                using var change = BeginSettlement(store);
                lease.VerifyBinding();
                if (_retain) change.MarkUncertain(entry);
                else change.Remove(entry, lease);
                change.Commit();
            }
            catch (Exception error) when (IsStorageFailure(error))
            {
                if (!_retain)
                    RepositoryEvidenceOutputMessages.ReportFileFailure(
                        $"Could not confirm release of slot {Slot}, owner {Owner:N}. Inspect the queue and all children before using {entry.Recovery}.");
                if (RepositoryEvidenceOutputMessages.IsReportedRefusal(error)) throw;
                throw QueueFailure(store.DirectoryPath, error);
            }
            finally
            {
                lease.Dispose();
                store.Dispose();
                if (_retain)
                    RepositoryEvidenceOutputMessages.ReportFileFailure(
                        $"Unconfirmed cleanup for slot {Slot}, owner {Owner:N}. After confirming all children stopped, use {entry.Recovery}.");
            }
        }
    }
}
