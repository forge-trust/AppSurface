using System.Text.Json;
using System.Text.Json.Serialization;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Serializes short FIFO transitions under a stable OS lock separate from the replaceable state.</summary>
/// <remarks>
/// The directory object is the Unix lock. On Windows the same native lease uses a persistent lock file.
/// Every owner retains a separate lease through waiting and execution. Losing a waiting lease permits
/// removal, but losing a granted lease only changes it to uncertain. All paths are opened without following links.
/// </remarks>
internal sealed class LocalEvidenceQueueStore : IDisposable
{
    private const int Format = 2;
    private const int MaximumBytes = 4 * 1024 * 1024;
    private const string StateName = "queue.json";
    private static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly CoverageRunOutputLease _root;
    private readonly string _identity;
    private readonly bool _allowInitialization;

    /// <summary>Gets the validated directory name for diagnostic output.</summary>
    internal string DirectoryPath => _root.ArtifactDirectoryPath;

    /// <summary>Durable owner identity. Slot zero means waiting. Uncertain grants always count against capacity.</summary>
    /// <param name="Ticket">Increasing FIFO number.</param>
    /// <param name="Owner">Run ID for owner-matched release or recovery.</param>
    /// <param name="LeaseIdentity">Stable native lease identity.</param>
    /// <param name="Slot">Zero while waiting or a one-based grant.</param>
    /// <param name="Uncertain">Whether child settlement still needs confirmation.</param>
    /// <param name="ReservedBytes">Zero while waiting, otherwise this grant's entire disk allowance.</param>
    internal sealed record Entry(long Ticket, Guid Owner, string LeaseIdentity, int Slot, bool Uncertain, long ReservedBytes)
    {
        /// <summary>Gets the single private component dedicated to this run, independent of PID and checkout.</summary>
        internal string LeaseName => $"owner-{Owner:N}";

        /// <summary>Gets the operator instruction for this exact grant.</summary>
        internal string Recovery => $"local-recover --slot {Slot} --owner {Owner:N}";
    }

    private sealed record Snapshot(int Version, string Root, long NextTicket, List<Entry> Entries);

    private LocalEvidenceQueueStore(CoverageRunOutputLease root, bool allowInitialization)
    {
        _root = root;
        _identity = Identity(root);
        _allowInitialization = allowInitialization;
    }

    /// <summary>Opens an existing private queue, or publishes a complete initial snapshot without replacing another creator.</summary>
    /// <param name="name">Absolute queue directory. Its parent must already exist.</param>
    /// <param name="create">False for recovery, which may never initialize state.</param>
    internal static LocalEvidenceQueueStore Open(string name, bool create)
    {
        if (!Path.IsPathFullyQualified(name))
            throw new ArgumentException("Expected an absolute validation queue path.", nameof(name));
        using var parent = CoverageRunOutputLease.AcquireArtifactDirectory(
            Path.GetDirectoryName(name) ?? throw new ArgumentException("Missing queue parent.", nameof(name)), false, false)
            ?? throw new DirectoryNotFoundException("Validation queue parent is missing.");
        var component = Path.GetFileName(name);
        var root = parent.OpenArtifactChildDirectory(component, requirePrivate: true);
        if (root is null && create && ReadBinding(parent, component) is not null)
        {
            // A concurrent first admission may have published both objects since the first lookup.
            root = parent.OpenArtifactChildDirectory(component, requirePrivate: true) ?? throw InvalidState();
        }
        if (root is null && create)
        {
            var stage = $".local-evidence-{Guid.NewGuid():N}";
            string identity;
            using (var candidate = parent.CreateArtifactDirectory(stage))
            {
                identity = candidate.ArtifactDirectoryIdentity;
                WriteFile(candidate, StateName, new Snapshot(Format, Identity(candidate), 1, []));
            }
            try
            {
                parent.MoveArtifactEntry(stage, parent, component, expectedSourceIdentity: identity);
            }
            catch (IOException)
            {
                // A concurrent creator may have published first. Only retire our own unpublished staging directory.
                using var winner = parent.OpenArtifactChildDirectory(component, requirePrivate: true);
                if (winner is null) throw;
                parent.DeleteArtifactEntry(stage, 3, identity);
            }
            root = parent.OpenArtifactChildDirectory(component, requirePrivate: true);
        }
        if (root is null) throw new IOException("The validation queue does not exist.");
        try { return new LocalEvidenceQueueStore(root, create); }
        catch { root.Dispose(); throw; }
    }

    // Keep the physical coordinator identity outside the movable queue tree. A lost or replaced
    // directory must never look like a first launch while its original owners can still write.
    private static string? ReadBinding(CoverageRunOutputLease parent, string component)
    {
        try
        {
            using var file = parent.OpenArtifactFile(component + ".identity", createNew: false);
            if (file.Length is <= 0 or > 1024) throw InvalidState();
            return JsonSerializer.Deserialize<string>(file) ?? throw InvalidState();
        }
        catch (FileNotFoundException) { return null; }
    }

    private void VerifyBinding()
    {
        using var parent = CoverageRunOutputLease.AcquireArtifactDirectory(
            Path.GetDirectoryName(DirectoryPath)!, createMissing: false, requirePrivate: false) ?? throw InvalidState();
        var component = Path.GetFileName(DirectoryPath);
        if (ReadBinding(parent, component) is { } binding)
        {
            if (binding != _identity) throw IdentityMismatch();
            return;
        }

        // Only initialize after validating the existing snapshot under its own lock. Never
        // replace a binding published by a racing creator or initialize during recovery.
        if (!_allowInitialization) throw InvalidState();
        var stage = $".local-evidence-{Guid.NewGuid():N}.tmp";
        var id = WriteFile(parent, stage, _identity);
        parent.MoveArtifactEntry(stage, parent, component + ".identity", expectedSourceIdentity: id,
            durableDirectoryEntry: true);
    }

    /// <summary>Attempts one nonblocking transaction. A null return means another short transition owns the lock.</summary>
    internal Transaction? TryBegin()
    {
        _root.VerifyArtifactBinding();
        var lease = TryLock(_root.ArtifactDirectoryPath, _root.ArtifactDirectoryIdentity);
        if (lease is null) return null;
        try
        {
            using var file = _root.OpenArtifactFile(StateName, createNew: false);
            if (file.Length is <= 0 or > MaximumBytes) throw InvalidState();
            var state = JsonSerializer.Deserialize<Snapshot>(file, Json) ?? throw InvalidState();
            // A drained v1 queue has no unpriced grants. Preserve its identity and ticket counter.
            if ((state.Version != Format && !(state.Version == 1 && state.Entries is { Count: 0 }))
                || state.NextTicket <= 0 || state.Entries is null)
                throw InvalidState();

            if (state.Root != _identity || _identity != Identity(_root)) throw IdentityMismatch();
            ValidateEntries(state);
            VerifyBinding();
            return new Transaction(this, lease, state.NextTicket, state.Entries);
        }
        catch { lease.Dispose(); throw; }
    }

    private static void ValidateEntries(Snapshot state)
    {
        long previous = 0;
        var slots = new HashSet<int>();
        var owners = new HashSet<Guid>();
        var sawWaiter = false;
        foreach (var entry in state.Entries)
        {
            if (entry is null || entry.Owner == Guid.Empty || !owners.Add(entry.Owner)
                || entry.Ticket <= previous || entry.Ticket >= state.NextTicket
                || string.IsNullOrEmpty(entry.LeaseIdentity))
                throw InvalidState();
            previous = entry.Ticket;

            if (entry.Slot == 0)
            {
                if (entry.ReservedBytes != 0 || entry.Uncertain) throw InvalidState();
                sawWaiter = true;
                continue;
            }

            // A grant after a waiting ticket would mean that a caller jumped the queue.
            if (sawWaiter || entry.Slot is < 1 or > LocalEvidenceProducerGate.Capacity
                || !LocalEvidenceDiskBudget.IsValidReservation(entry.ReservedBytes) || !slots.Add(entry.Slot))
                throw InvalidState();
        }
    }

    private static IOException InvalidState() =>
        new("Inconsistent or incompatible queue. Inspect the running validator versions and reservations before migration.");

    private IOException IdentityMismatch() =>
        RepositoryEvidenceOutputMessages.ReportRefusal($"The saved queue identity does not match the directory at '{DirectoryPath}'. " +
            "Preserve the queue and its .identity file. Follow 'Recover damaged queue storage' in " +
            "tools/ForgeTrust.AppSurface.Evidence.Validation/README.md before retrying.");

    private static string Identity(CoverageRunOutputLease directory)
    {
        var id = directory.ArtifactDirectoryIdentity;
        if (!OperatingSystem.IsWindows()) return id;
        using var handle = directory.OpenArtifactOperationLock(requirePrivate: true);
        return id + "/" + CoverageRunOutputLease.GetArtifactObjectIdentity(handle);
    }

    /// <summary>Locks only the physical directory that was inspected, even if another path has since taken its name.</summary>
    /// <param name="path">Absolute directory name to reopen under an exclusive native lease.</param>
    /// <param name="expectedIdentity">Physical identity of the retained directory handle.</param>
    /// <returns>Null for contention. A changed identity fails the transaction.</returns>
    internal static CoverageArtifactOperationLease? TryLock(string path, string expectedIdentity)
    {
        try
        {
            var lease = CoverageArtifactOperationLease.Acquire(path, exclusive: true);
            if (lease.PhysicalIdentity == expectedIdentity) return lease;
            lease.Dispose();
            throw InvalidState();
        }
        catch (Exception failure) when (CoverageArtifactOperationLease.IsContention(failure))
        {
            return null;
        }
    }

    private static string WriteFile<T>(CoverageRunOutputLease root, string name, T snapshot)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json);
        if (bytes.Length > MaximumBytes) throw InvalidState();
        using var stream = root.OpenArtifactFile(name, createNew: true);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
        return CoverageRunOutputLease.GetArtifactObjectIdentity(stream.SafeFileHandle);
    }

    /// <summary>Holds the short machine lock while inspecting and committing exactly one complete queue snapshot.</summary>
    internal sealed class Transaction(LocalEvidenceQueueStore store, CoverageArtifactOperationLease lease,
        long nextTicket, List<Entry> entries) : IDisposable
    {
        private readonly List<(Entry Entry, CoverageArtifactOperationLease? Owner)> _removed = [];
        private long _nextTicket = nextTicket;
        private bool _dirty;

        /// <summary>Gets all reservations and waiters, in ticket order, for this locked decision only.</summary>
        internal IReadOnlyList<Entry> Entries => entries;

        /// <summary>Creates a new, leased waiter under the lock. The caller keeps the returned lease until settlement.</summary>
        internal (Entry Entry, CoverageArtifactOperationLease Lease) Enqueue()
        {
            var ticket = _nextTicket;
            _nextTicket = checked(ticket + 1);
            var owner = Guid.NewGuid();
            using var directory = store._root.CreateArtifactDirectory($"owner-{owner:N}");
            var entry = new Entry(ticket, owner, Identity(directory), 0, false, 0);
            var handle = TryLock(directory.ArtifactDirectoryPath, directory.ArtifactDirectoryIdentity) ?? throw InvalidState();
            entries.Add(entry);
            _dirty = true;
            return (entry, handle);
        }

        /// <summary>Probes each other live lease. An inaccessible lease is an error, never evidence of death.</summary>
        /// <param name="caller">This invocation's owner ID, or empty for an independent observer.</param>
        internal void ObserveOwners(Guid caller)
        {
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                var entry = entries[i];
                if (entry.Owner == caller || entry.Uncertain) continue;
                if (!IsAbandoned(entry)) continue;
                if (entry.Slot == 0) Remove(entry);
                else MarkUncertain(entry);
            }
        }

        private bool IsAbandoned(Entry entry)
        {
            using var directory = store._root.OpenArtifactChildDirectory(entry.LeaseName, requirePrivate: true)
                ?? throw InvalidState();
            if (Identity(directory) != entry.LeaseIdentity) throw InvalidState();
            using var probe = TryLock(directory.ArtifactDirectoryPath, directory.ArtifactDirectoryIdentity);
            return probe is not null;
        }

        /// <summary>Reserves the first free physical slot for this exact oldest waiting ticket.</summary>
        /// <param name="entry">Oldest live waiting ticket.</param>
        /// <param name="reservedBytes">Allowance admitted under this lock, held until release or recovery.</param>
        internal Entry Grant(Entry entry, long reservedBytes)
        {
            if (!LocalEvidenceDiskBudget.IsValidReservation(reservedBytes) || entries.FirstOrDefault(e => e.Slot == 0) != entry)
                throw InvalidState();
            var slot = Enumerable.Range(1, LocalEvidenceProducerGate.Capacity)
                .First(n => entries.All(e => e.Slot != n));
            var granted = entry with { Slot = slot, ReservedBytes = reservedBytes };
            entries[entries.IndexOf(entry)] = granted;
            _dirty = true;
            return granted;
        }

        /// <summary>Retains a matching grant and its disk allowance until explicit, owner-matched repair.</summary>
        internal void MarkUncertain(Entry entry)
        {
            var index = entries.IndexOf(entry);
            if (index < 0 || entry.Slot == 0) throw InvalidState();
            entries[index] = entry with { Uncertain = true };
            _dirty = true;
        }

        /// <summary>Schedules retirement of the exact ticket after the new snapshot is published.</summary>
        /// <param name="entry">The current waiting or granted entry.</param>
        /// <param name="owner">The live caller's lease, or null for an abandoned ticket. The caller still owns disposal on failure.</param>
        internal void Remove(Entry entry, CoverageArtifactOperationLease? owner = null)
        {
            if (!entries.Remove(entry)) throw InvalidState();
            _removed.Add((entry, owner));
            _dirty = true;
        }

        /// <summary>Closes the caller's lease and retires its directory only if the ticket never reached the snapshot.</summary>
        internal void DiscardUnpublished(Entry entry, CoverageArtifactOperationLease owner)
        {
            if (entries.Any(e => e.Owner == entry.Owner)) throw InvalidState();
            Retire(entry, owner);
        }

        /// <summary>Releases a verified operator-selected owner only after independently obtaining its OS lease.</summary>
        internal void Recover(int slot, Guid owner)
        {
            var entry = entries.SingleOrDefault(e => e.Slot == slot && e.Owner == owner);
            if (slot <= 0 || entry is null || !IsAbandoned(entry))
                throw RepositoryEvidenceOutputMessages.ReportRefusal(
                    "Cannot recover this reservation. Verify the slot and owner and confirm all commands have stopped.");
            Remove(entry);
        }

        /// <summary>Publishes changed metadata first. Retires private lease directories only after they leave the snapshot.</summary>
        internal void Commit()
        {
            if (!_dirty) return;
            lease.VerifyBinding();
            var root = store._root;
            if (Identity(root) != store._identity) throw InvalidState();
            var stage = $"state-{Guid.NewGuid():N}.tmp";
            var identity = WriteFile(root, stage, new Snapshot(Format, store._identity, _nextTicket, entries));
            root.MoveArtifactEntry(stage, root, StateName, replaceFile: true, expectedSourceIdentity: identity,
                durableDirectoryEntry: true);
            _dirty = false;

            foreach (var (removed, owner) in _removed) Retire(removed, owner);
            _removed.Clear();
        }

        private void Retire(Entry removed, CoverageArtifactOperationLease? owner)
        {
            var root = store._root;
            try
            {
                string id;
                using (var directory = root.OpenArtifactChildDirectory(removed.LeaseName, requirePrivate: true))
                {
                    if (directory is null || Identity(directory) != removed.LeaseIdentity) return;
                    id = directory.ArtifactDirectoryIdentity;
                    // The queue lock and verified directory still pin this retirement. Windows cannot
                    // empty the directory while our handle keeps its lock file pending deletion.
                    owner?.Dispose();
                }
                root.DeleteArtifactEntry(removed.LeaseName, 2, id);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                RepositoryEvidenceOutputMessages.ReportFileFailure($"Retired lease metadata for {removed.Owner:N} could not be removed. Inspect the validation queue.");
            }
        }

        /// <summary>Releases the short lock. An uncommitted snapshot is discarded.</summary>
        public void Dispose() => lease.Dispose();
    }

    /// <summary>Releases this process's retained path handles without altering queue state.</summary>
    public void Dispose() => _root.Dispose();
}
