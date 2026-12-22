using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Describes the explicitly owned current-run files eligible for a verified snapshot.</summary>
/// <param name="ManifestBase">Bounded run metadata used as the base of the completed archive manifest.</param>
/// <param name="Inventory">The producer-supplied inventory; the store never discovers files to adopt.</param>
/// <param name="OutputPath">The existing output directory containing current artifacts.</param>
/// <param name="RepositoryPath">The repository or worktree associated with the output.</param>
internal sealed record CoverageArtifactCurrentRun(
    CoverageArtifactRunManifest ManifestBase,
    IReadOnlyList<CoverageArtifactInventoryEntry> Inventory,
    string OutputPath,
    string RepositoryPath);

/// <summary>A bounded point-in-time view of the private coverage artifact domain.</summary>
internal sealed record CoverageArtifactStoreStatus(
    string RootPath,
    CoverageArtifactPolicy Policy,
    int RegisteredRuns,
    int CurrentRuns,
    int ArchivedRuns,
    long CurrentBytes,
    long ArchivedBytes,
    bool IsComplete,
    string? IncompleteReason)
{
    /// <summary>Gets archived bytes protected by explicit pins, separate from current output bytes.</summary>
    internal long PinnedBytes { get; init; }
    /// <summary>Gets bytes reserved for active or unreconciled staging; not a measurement of reclaimable bytes.</summary>
    internal long StagingReservedBytes { get; init; }
    /// <summary>Gets bounded metadata bytes read for this observation.</summary>
    internal long MetadataBytes { get; init; }
    /// <summary>Gets bounded expiry receipts retained for the last seven days.</summary>
    internal int ExpiryReceiptCount { get; init; }
    /// <summary>Gets recent overflow observations; repeated observations are never added to exact current totals.</summary>
    internal IReadOnlyList<CoverageArtifactOverflowObservation> OverflowObservations { get; init; } = [];
}

/// <summary>A recent capacity observation, never ownership authority or an exact domain total.</summary>
internal sealed record CoverageArtifactOverflowObservation(string RunId, long Bytes, DateTimeOffset ObservedAtUtc);

/// <summary>Coordinates private coverage artifact metadata and verified historical snapshots.</summary>
/// <remarks>
/// The store manages only producer-registered inventories and its own complete archives. Current
/// output remains at its existing path. Metadata is versioned and bounded; unknown or invalid state
/// fails closed and is never treated as permission to adopt or delete files.
/// </remarks>
internal sealed class CoverageArtifactStore : IDisposable
{
    private const string MarkerName = "store.json";
    private const string RegistryName = "registry.json";
    private const string PolicyName = "policy.json";
    private const string ArchivesName = "archives";
    private const string StagingName = "staging";
    private const string RegistryStageName = ".registry-write.json";
    private readonly TimeProvider _clock;
    private readonly bool _readOnly;
    private readonly bool _initialized;
    private bool _disposed;

    private CoverageArtifactStore(string rootPath, TimeProvider clock, CoverageArtifactPolicy policy, bool readOnly = false, bool initialized = true)
    {
        RootPath = rootPath;
        _clock = clock;
        Policy = policy;
        _readOnly = readOnly;
        _initialized = initialized;
    }

    /// <summary>Gets the canonical private domain root.</summary>
    internal string RootPath { get; }

    /// <summary>Gets the fully validated effective retention policy.</summary>
    internal CoverageArtifactPolicy Policy { get; }

    /// <summary>Previews or explicitly creates a separate, empty private domain without accessing the configured old domain.</summary>
    /// <param name="destination">Explicit fresh absolute directory beneath an existing non-linked parent.</param>
    /// <param name="apply">False validates a non-mutating preview; true atomically creates the private destination.</param>
    /// <param name="cancellationToken">Cancellation checked before creation and each initialization step.</param>
    /// <param name="beforeRegistryPublication">Optional per-call interruption seam after marker publication; production omits it.</param>
    /// <param name="onDirectoryCreated">Optional observation immediately after native root creation, including when later validation fails.</param>
    /// <param name="beforeDestinationInspection">Optional race seam after retaining the parent and before inspecting the destination; production omits it.</param>
    /// <param name="beforeDestinationReopen">Optional per-call race seam after the attributes probe and before reopening the destination; production omits it.</param>
    /// <returns>The normalized destination path. No history, registrations, pins or deletion authority are transferred.</returns>
    /// <remarks>
    /// Existing destinations are always refused, including empty or valid stores. Creation uses the retained
    /// parent's no-replace primitive. Cancellation or failure preserves any created private directory and
    /// metadata for inspection; retry with a different fresh destination rather than adopting a partial result.
    /// This is the safe schema-v1 alternative when independent continuity cannot be established.
    /// </remarks>
    internal static string CreateNewDomain(string destination, bool apply, CancellationToken cancellationToken, Action? beforeRegistryPublication = null,
        Action? onDirectoryCreated = null, Action? beforeDestinationInspection = null, Action? beforeDestinationReopen = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        if (!Path.IsPathFullyQualified(destination)) throw new ArgumentException("An absolute new-domain destination is required.", nameof(destination));
        var root = CoverageRunOutputLease.NormalizePlatformPath(Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)));
        RejectBroadStoreRoot(root);
        cancellationToken.ThrowIfCancellationRequested();
        using var parent = CoverageRunOutputLease.AcquireArtifactDirectory(Path.GetDirectoryName(root)!, false, false)
            ?? throw new DirectoryNotFoundException("The fresh domain's parent must already exist.");
        beforeDestinationInspection?.Invoke();
        // File/directory Exists helpers suppress errors and the Windows directory-only
        // probe reports a regular file as absent. Treat any named entry as occupied.
        FileAttributes? existingAttributes;
        try { existingAttributes = File.GetAttributes(root); }
        catch (FileNotFoundException) { existingAttributes = null; }
        catch (DirectoryNotFoundException) { existingAttributes = null; }
        if (existingAttributes.HasValue)
            throw new IOException("The new domain destination already exists; preserve it and choose a fresh path.");
        beforeDestinationReopen?.Invoke();
        using (var existing = CoverageRunOutputLease.AcquireArtifactDirectory(root, false, false))
            if (existing is not null) throw new IOException("The new domain destination already exists; preserve it and choose a fresh path.");
        parent.VerifyArtifactBinding();
        if (!apply) return root;
        cancellationToken.ThrowIfCancellationRequested();
        using var directory = parent.CreateArtifactDirectory(Path.GetFileName(root), onCreated: onDirectoryCreated);
        using var initialization = CoverageArtifactOperationLease.Acquire(root, exclusive: true);
        initialization.VerifyBinding();
        directory.VerifyArtifactBinding();
        cancellationToken.ThrowIfCancellationRequested();
        WriteNewJson(directory, MarkerName, new StoreMarker(1, directory.ArtifactDirectoryIdentity));
        EnsurePrivateChild(directory, ArchivesName);
        EnsurePrivateChild(directory, StagingName);
        cancellationToken.ThrowIfCancellationRequested();
        _ = CoverageArtifactCapability.Verify(Path.Join(root, StagingName));
        beforeRegistryPublication?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        WriteNewJson(directory, RegistryName, StoreRegistry.Empty);
        directory.VerifyArtifactBinding();
        return root;
    }

    /// <summary>Opens or creates the current user's private artifact domain.</summary>
    /// <param name="overrideHome">Optional isolated domain root, primarily for explicit local configuration and tests.</param>
    /// <param name="clock">Optional clock for deterministic timestamps and maintenance budgets.</param>
    /// <param name="observeIdentity">Per-call marker comparison seam; omission observes the retained native directory. It never replaces live binding checks.</param>
    /// <exception cref="IOException">The root is broad, linked, unsupported, or contains unknown store state.</exception>
    /// <exception cref="InvalidDataException">The marker, registry, or policy has an unsupported or invalid schema.</exception>
    internal static CoverageArtifactStore Open(string? overrideHome = null, TimeProvider? clock = null,
        Func<CoverageRunOutputLease, string>? observeIdentity = null)
    {
        var configuredOverride = overrideHome ?? Environment.GetEnvironmentVariable("APPSURFACE_ARTIFACT_HOME");
        var root = string.IsNullOrWhiteSpace(configuredOverride)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ForgeTrust", "AppSurface", "artifacts", "v1")
            : Path.GetFullPath(configuredOverride);
        if (string.IsNullOrWhiteSpace(root)) throw new IOException("The current user's local application-data directory is unavailable.");
        root = CoverageRunOutputLease.NormalizePlatformPath(Path.GetFullPath(root));
        RejectBroadStoreRoot(root);

        using var directory = CoverageRunOutputLease.AcquireArtifactDirectory(root, createMissing: true, requirePrivate: true)
            ?? throw new IOException("Unable to open the private artifact domain.");
        var firstEntries = directory.EnumerateArtifactEntries(16);
        var alreadyInitialized = firstEntries.Any(entry => entry.Name == MarkerName)
            && firstEntries.Any(entry => entry.Name == RegistryName);
        using var initialization = CoverageArtifactOperationLease.Acquire(root, exclusive: !alreadyInitialized);
        initialization.VerifyBinding();
        var entries = directory.EnumerateArtifactEntries(16);
        var allowed = new HashSet<string>([MarkerName, RegistryName, PolicyName, ArchivesName, StagingName, ".appsurface-coverage-operation.lock", CoverageArtifactOperationLease.CandidateLockFileName], StringComparer.Ordinal);
        if (entries.Any(entry => !allowed.Contains(entry.Name)))
            throw new IOException("The artifact domain contains unknown entries; preserve it for inspection.");

        var identity = directory.ArtifactDirectoryIdentity;
        var marker = ReadMarker(directory);
        var initializing = marker is null;
        if (marker is null)
        {
            if (entries.Any(entry => entry.Name != ".appsurface-coverage-operation.lock"))
                throw CoverageArtifactStoreFailure.MarkMissing(new IOException("An unmarked non-empty artifact domain is not owned by AppSurface."));
            WriteNewJson(directory, MarkerName, new StoreMarker(1, identity));
        }
        else ValidateMarker(marker, observeIdentity is null ? identity : observeIdentity(directory));

        EnsurePrivateChild(directory, ArchivesName);
        EnsurePrivateChild(directory, StagingName);

        _ = CoverageArtifactCapability.Verify(Path.Join(root, StagingName));
        var policy = ReadOptionalPolicy(directory) ?? DefaultPolicy();
        if (ReadOptionalJson<StoreRegistry>(directory, RegistryName, CoverageArtifactLimits.RegistryMaxBytes) is null)
        {
            if (!initializing) throw CoverageArtifactStoreFailure.Invalid(CoverageArtifactStoreFailureKind.RegistryInvalid);
            WriteNewJson(directory, RegistryName, StoreRegistry.Empty);
        }
        _ = ReadRegistry(directory);
        return new CoverageArtifactStore(root, clock ?? TimeProvider.System, policy);
    }

    /// <summary>Opens an existing private domain for status reads without creating or repairing any filesystem entry.</summary>
    /// <param name="overrideHome">Optional isolated domain root used by explicit configuration and tests.</param>
    /// <param name="clock">Optional clock retained for API symmetry; reads do not use it.</param>
    /// <param name="observeIdentity">Per-call marker comparison seam; omission observes the retained native directory. Simulated observations are not native lifecycle evidence.</param>
    /// <returns>A read-only store; an absent domain is represented by an empty in-memory status view.</returns>
    internal static CoverageArtifactStore OpenReadOnly(string? overrideHome = null, TimeProvider? clock = null,
        Func<CoverageRunOutputLease, string>? observeIdentity = null)
    {
        var configuredOverride = overrideHome ?? Environment.GetEnvironmentVariable("APPSURFACE_ARTIFACT_HOME");
        var root = string.IsNullOrWhiteSpace(configuredOverride)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ForgeTrust", "AppSurface", "artifacts", "v1")
            : Path.GetFullPath(configuredOverride);
        if (string.IsNullOrWhiteSpace(root)) throw new IOException("The current user's local application-data directory is unavailable.");
        root = CoverageRunOutputLease.NormalizePlatformPath(Path.GetFullPath(root));
        RejectBroadStoreRoot(root);
        var directory = CoverageRunOutputLease.AcquireArtifactDirectory(root, createMissing: false, requirePrivate: true);
        if (directory is null)
            return new CoverageArtifactStore(root, clock ?? TimeProvider.System, DefaultPolicy(), readOnly: true, initialized: false);
        using (directory)
        {
            var allowed = new HashSet<string>([MarkerName, RegistryName, PolicyName, ArchivesName, StagingName, ".appsurface-coverage-operation.lock", CoverageArtifactOperationLease.CandidateLockFileName], StringComparer.Ordinal);
            if (directory.EnumerateArtifactEntries(16).Any(entry => !allowed.Contains(entry.Name)))
                throw new IOException("The artifact domain contains unknown entries; preserve it for inspection.");
            var identity = directory.ArtifactDirectoryIdentity;
            var marker = ReadMarker(directory)
                ?? throw CoverageArtifactStoreFailure.Invalid(CoverageArtifactStoreFailureKind.MarkerMissing);
            ValidateMarker(marker, observeIdentity is null ? identity : observeIdentity(directory));
            foreach (var name in new[] { ArchivesName, StagingName })
            {
                using var child = CoverageRunOutputLease.AcquireArtifactDirectory(Path.Join(root, name), false, true)
                    ?? throw new InvalidDataException("The marked artifact domain is missing a required private directory.");
            }
            _ = ReadRegistry(directory);
            var policy = ReadOptionalPolicy(directory) ?? DefaultPolicy();
            return new CoverageArtifactStore(root, clock ?? TimeProvider.System, policy, readOnly: true);
        }
    }

    /// <summary>Registers one producer-owned current output and inventory.</summary>
    /// <param name="run">The explicit current run supplied by the producer.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    internal Task RegisterAsync(CoverageArtifactCurrentRun run, CancellationToken cancellationToken)
    {
        ThrowIfReadOnly();
        ArgumentNullException.ThrowIfNull(run);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ValidateRun(run);
        using var operation = CoverageArtifactOperationLease.Acquire(RootPath, exclusive: true);
        operation.VerifyBinding();
        using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
        var registry = ReadRegistry(root);
        var outputIdentity = GetDirectoryIdentity(run.OutputPath);
        var repositoryIdentity = GetDirectoryIdentity(run.RepositoryPath);
        var now = _clock.GetUtcNow();
        var prior = registry.Registrations.SingleOrDefault(item => item.RunId == run.ManifestBase.RunId);
        var item = new StoreRegistration(
            run.ManifestBase.RunId,
            outputIdentity,
            repositoryIdentity,
            Path.GetFullPath(run.OutputPath),
            Path.GetFullPath(run.RepositoryPath),
            run.ManifestBase.Outcome,
            run.ManifestBase.CreatedAtUtc,
            now,
            run.Inventory.Sum(file => file.Length),
            run.ManifestBase.Version,
            run.ManifestBase.Provenance,
            run.Inventory.ToArray(),
            Archived: prior?.Archived ?? false,
            Current: true,
            Pinned: prior?.Pinned ?? false,
            ArchiveBytes: prior?.ArchiveBytes ?? 0)
        {
            ArchivedAtUtc = prior?.ArchivedAtUtc
        };
        var registrations = registry.Registrations
            .Where(existing => existing.Current || existing.Pinned || existing.Archived
                || now - existing.ObservedAtUtc <= TimeSpan.FromDays(CoverageArtifactLimits.ExpiryReceiptMaxAgeDays))
            .Where(existing => existing.RunId != item.RunId)
            .Select(existing => existing.OutputIdentity == outputIdentity ? existing with { Current = false } : existing)
            .Append(item).ToArray();
        var overflow = registry.OverflowObservations;
        var complete = registry.IsComplete;
        var reason = registry.IncompleteReason;
        var proposedRegistry = registry with { Registrations = registrations };
        if (registrations.Length > CoverageArtifactLimits.MaximumRegistrations
            || JsonSerializer.SerializeToUtf8Bytes(proposedRegistry, JsonOptions).Length
                > CoverageArtifactLimits.RegistryMaxBytes - CoverageArtifactLimits.OverflowObservationReserveBytes)
        {
            registrations = registry.Registrations
                .Select(existing => existing.OutputIdentity == outputIdentity ? existing with { Current = false } : existing)
                .ToArray();
            overflow = overflow.Append(new OverflowObservation(item.RunId, outputIdentity, item.CurrentBytes, now))
                .TakeLast(CoverageArtifactLimits.MaximumOverflowObservations).ToArray();
            complete = false;
            reason = "registration limit reached; retained overflow observations are lower bounds";
        }
        PersistRegistry(root, registry with
        {
            Registrations = registrations,
            OverflowObservations = overflow,
            IsComplete = complete,
            IncompleteReason = reason
        });
        if (registrations.All(existing => existing.RunId != item.RunId))
            throw new InvalidDataException("The artifact registry registration limit was reached; status is a lower bound.");
        return Task.CompletedTask;
    }

    /// <summary>Creates a complete, verified archive of the supplied registered current run.</summary>
    /// <param name="run">The current output and explicit inventory to snapshot.</param>
    /// <param name="pin">Whether to protect the resulting archive from automatic expiry.</param>
    /// <param name="automatic">Whether automatic-work byte and time caps apply.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <param name="sourceLeaseHeld">Whether the caller already holds exclusive source-output authority.</param>
    /// <param name="routineBudget">Optional invocation-wide cooperative budget shared with maintenance.</param>
    /// <returns>The complete manifest published in the archive.</returns>
    internal async Task<CoverageArtifactRunManifest> SnapshotAsync(
        CoverageArtifactCurrentRun run,
        bool pin,
        bool automatic,
        CancellationToken cancellationToken,
        bool sourceLeaseHeld = false,
        CoverageArtifactWorkBudget? routineBudget = null)
    {
        ThrowIfReadOnly();
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ValidateRun(run);
        var work = routineBudget ?? new CoverageArtifactWorkBudget(_clock, automatic
            ? TimeSpan.FromMilliseconds(CoverageArtifactLimits.RoutineMaintenanceBudgetMilliseconds) : null);
        work.Check(cancellationToken);
        var total = run.Inventory.Aggregate(0L, (sum, file) => checked(sum + file.Length));
        var cap = automatic ? CoverageArtifactLimits.AutomaticSnapshotMaxOriginalBytes : CoverageArtifactLimits.ExplicitExpandedMaxBytes;
        if (total > cap) throw new InvalidDataException("The run inventory exceeds the snapshot byte limit.");
        if (automatic && Policy.HistoryMaxBytes == 0)
            throw new InvalidDataException("Automatic history publication is disabled by the user policy.");
        using var sourceLease = sourceLeaseHeld ? null : CoverageArtifactOperationLease.Acquire(run.OutputPath, exclusive: false);
        sourceLease?.VerifyBinding();
        StoreRegistration registration;
        string reservationId;
        using (var operation = CoverageArtifactOperationLease.Acquire(RootPath, exclusive: true))
        {
            operation.VerifyBinding();
            using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
            var registry = ReadRegistry(root);
            registration = registry.Registrations.SingleOrDefault(item => item.RunId == run.ManifestBase.RunId)
                ?? throw new InvalidDataException("The current run must be registered before snapshot publication.");
            if (!string.Equals(registration.OutputIdentity, GetDirectoryIdentity(run.OutputPath), StringComparison.Ordinal)
                || !string.Equals(registration.RepositoryIdentity, GetDirectoryIdentity(run.RepositoryPath), StringComparison.Ordinal))
                throw new IOException("The registered output or repository identity changed.");
            if (registration.Archived)
            {
                // Release metadata before waiting for the candidate or hashing payloads.
                root.Dispose();
                operation.Dispose();
                var existingPath = Path.Join(RootPath, ArchivesName, run.ManifestBase.RunId);
                using var candidate = AcquireCandidateLease(existingPath, pin);
                candidate.VerifyBinding();
                using var existing = CoverageRunOutputLease.AcquireArtifactDirectory(existingPath, false, true)
                    ?? throw new IOException("The archive registration has no verified archive directory.");
                var existingManifest = ReadManifest(existing);
                if (!existingManifest.Complete || existingManifest.RunId != run.ManifestBase.RunId)
                    throw new InvalidDataException("An existing archive is incomplete or mismatched.");
                await CoverageArtifactArchive.VerifyPayloadsAsync(existingPath, existingManifest, cancellationToken, work).ConfigureAwait(false);
                candidate.VerifyBinding();
                if (pin)
                {
                    using var metadata = CoverageArtifactOperationLease.Acquire(RootPath, true);
                    metadata.VerifyBinding();
                    using var latestRoot = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
                    var latest = ReadRegistry(latestRoot);
                    if (!latest.Registrations.Any(item => item.RunId == run.ManifestBase.RunId && item.Archived))
                        throw new InvalidDataException("The verified archive is no longer registered.");
                    PersistRegistry(latestRoot, latest with { Registrations = UpdatePin(latest.Registrations, run.ManifestBase.RunId, true) });
                }
                return existingManifest;
            }
            reservationId = Guid.NewGuid().ToString("N");
            var reserveBytes = automatic ? CoverageArtifactLimits.AutomaticSnapshotMaxStagingBytes : CoverageArtifactLimits.DomainStagingMaxBytes;
            if (registry.Reservations.Sum(reservation => reservation.Bytes) + reserveBytes > CoverageArtifactLimits.DomainStagingMaxBytes)
                throw new IOException("The private artifact staging reservation limit is exhausted.");
            PersistRegistry(root, registry with
            {
                Reservations = registry.Reservations.Append(new StoreReservation(
                    reservationId, run.ManifestBase.RunId, reserveBytes, _clock.GetUtcNow(), pin)).ToArray()
            });
        }
        var stageName = "run-" + reservationId;
        var published = false;
        try
        {
            var archivePath = Path.Join(RootPath, ArchivesName, run.ManifestBase.RunId);
            if (Directory.Exists(archivePath) || File.Exists(archivePath))
                throw new IOException("An unregistered archive occupies the requested run identifier; preserve it for inspection.");

            var stagingPath = Path.Join(RootPath, StagingName);
            using var staging = CoverageRunOutputLease.AcquireArtifactDirectory(stagingPath, false, true)!;
            staging.CreateArtifactDirectory(stageName).Dispose();
            using var stage = CoverageRunOutputLease.AcquireArtifactDirectory(Path.Join(staging.ArtifactDirectoryPath, stageName), false, true, allowWindowsRenameSharing: true)!;
            using var stageOperation = AcquireCandidateLease(stage.ArtifactDirectoryPath, true);
            var budget = work.Remaining;
            var manifestBase = run.ManifestBase with
            {
                OutputIdentity = registration.OutputIdentity,
                RepositoryIdentity = registration.RepositoryIdentity,
                Provenance = run.ManifestBase.Provenance,
                Version = string.IsNullOrWhiteSpace(run.ManifestBase.Version) ? CoverageArtifactInventory.ProducingVersion : run.ManifestBase.Version,
                Complete = false,
            };
            var complete = await CoverageArtifactArchive.StageAsync(
                run.OutputPath, stage.ArtifactDirectoryPath, manifestBase, run.Inventory, cap,
                automatic ? CoverageArtifactLimits.AutomaticSnapshotMaxStagingBytes : CoverageArtifactLimits.DomainStagingMaxBytes,
                _clock, budget, cancellationToken).ConfigureAwait(false);
            using (var manifestFile = stage.OpenArtifactFile("manifest.json", createNew: true))
                CoverageArtifactArchive.WriteManifest(manifestFile, complete with { Complete = true });
            cancellationToken.ThrowIfCancellationRequested();
            var completedManifest = complete with { Complete = true };
            using var archives = CoverageRunOutputLease.AcquireArtifactDirectory(Path.Join(RootPath, ArchivesName), false, true)!;
            var identity = stage.ArtifactDirectoryIdentity;
            stageOperation.Dispose();
            stage.Dispose();
            work.Check(cancellationToken);
            staging.MoveArtifactEntry(stageName, archives, run.ManifestBase.RunId, expectedSourceIdentity: identity);
            published = true;
            var archiveBytes = DirectoryBytes(Path.Join(RootPath, ArchivesName, run.ManifestBase.RunId));
            using (var operation = CoverageArtifactOperationLease.Acquire(RootPath, exclusive: true))
            {
                operation.VerifyBinding();
                using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
                var registry = ReadRegistry(root);
                var updated = registry.Registrations.Select(item => item.RunId == run.ManifestBase.RunId
                    ? item with { Archived = true, Pinned = pin, ArchiveBytes = archiveBytes, ArchivedAtUtc = completedManifest.ArchivedAtUtc, ObservedAtUtc = _clock.GetUtcNow() }
                    : item).ToArray();
                PersistRegistry(root, registry with
                {
                    Registrations = updated,
                    Reservations = registry.Reservations.Where(reservation => reservation.Id != reservationId).ToArray()
                });
            }
            return completedManifest;
        }
        finally
        {
            // Only this invocation's retained, exclusively leased stage may be reclaimed here.
            // A published but unregistered archive remains preserved with its reservation.
            if (!published) ReleaseFailedSnapshot(reservationId, stageName);
        }
    }

    private void ReleaseFailedSnapshot(string reservationId, string stageName)
    {
        try
        {
            using var staging = CoverageRunOutputLease.AcquireArtifactDirectory(Path.Join(RootPath, StagingName), false, true)!;
            var candidate = staging.EnumerateArtifactEntries(CoverageArtifactLimits.MaximumOverflowObservations + 2)
                .SingleOrDefault(entry => entry.Name == stageName);
            if (candidate is not null)
            {
                using var stageLease = AcquireCandidateLease(Path.Join(staging.ArtifactDirectoryPath, stageName), true);
                stageLease.VerifyBinding();
                staging.DeleteArtifactEntry(stageName, CoverageArtifactLimits.MaximumFiles + 3, candidate.Identity);
            }
            using var operation = CoverageArtifactOperationLease.Acquire(RootPath, true);
            operation.VerifyBinding();
            using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
            var registry = ReadRegistry(root);
            PersistRegistry(root, registry with { Reservations = registry.Reservations.Where(item => item.Id != reservationId).ToArray() });
        }
        catch (Exception exception) when (IsOptionalFailure(exception))
        {
            // Unknown/active remnants and their accounting are preserved. Recovery never masks the primary error.
        }
    }

    /// <summary>Returns the registered current run for the same physical output directory, if present.</summary>
    /// <param name="outputPath">The output directory whose recorded physical identity is checked.</param>
    internal CoverageArtifactCurrentRun? GetCurrentRun(string outputPath)
    {
        ThrowIfDisposed();
        if (!_initialized) return null;
        using var operation = _readOnly ? null : CoverageArtifactOperationLease.Acquire(RootPath, exclusive: false);
        operation?.VerifyBinding();
        using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
        var identity = GetDirectoryIdentity(outputPath);
        var latest = ReadRegistry(root).Registrations
            .Where(item => item.OutputIdentity == identity && item.Current)
            .OrderByDescending(item => item.ObservedAtUtc)
            .FirstOrDefault();
        if (latest is null) return null;
        return ToCurrentRun(latest);
    }

    /// <summary>Checks whether a registered current output already has a complete, integrity-verified archive.</summary>
    /// <param name="outputPath">Existing output whose current registration is inspected without adoption.</param>
    /// <param name="token">Caller cancellation while verifying payloads.</param>
    internal async Task<bool> HasVerifiedArchiveAsync(string outputPath, CancellationToken token)
    {
        var current = GetCurrentRun(outputPath);
        if (current is null) return false;
        var path = Path.Join(RootPath, ArchivesName, current.ManifestBase.RunId);
        if (!Directory.Exists(path)) return false;
        using var candidate = AcquireCandidateLease(path, false);
        candidate.VerifyBinding();
        using var archive = CoverageRunOutputLease.AcquireArtifactDirectory(path, false, true)!;
        var manifest = ReadManifest(archive);
        if (manifest.RunId != current.ManifestBase.RunId) return false;
        await CoverageArtifactArchive.VerifyPayloadsAsync(path, manifest, token).ConfigureAwait(false);
        return true;
    }

    /// <summary>Reads a bounded status snapshot without changing current outputs or archives.</summary>
    internal CoverageArtifactStoreStatus GetStatus()
    {
        ThrowIfDisposed();
        if (!_initialized)
            return new(RootPath, Policy, 0, 0, 0, 0, 0, true, null);
        using var operation = _readOnly ? null : CoverageArtifactOperationLease.Acquire(RootPath, exclusive: false);
        operation?.VerifyBinding();
        using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
        var registry = ReadRegistry(root);
        return new(RootPath, Policy, registry.Registrations.Length,
            registry.Registrations.Count(item => item.Current),
            registry.Registrations.Count(item => item.Archived),
            registry.Registrations.Where(item => item.Current).Sum(item => item.CurrentBytes),
            registry.Registrations.Where(item => item.Archived).Sum(item => item.ArchiveBytes),
            registry.IsComplete, registry.IncompleteReason)
        {
            ExpiryReceiptCount = registry.ExpiryReceipts.Length,
            PinnedBytes = registry.Registrations.Where(item => item.Archived && item.Pinned).Sum(item => item.ArchiveBytes),
            StagingReservedBytes = registry.Reservations.Sum(item => item.Bytes),
            MetadataBytes = MetadataBytes(root),
            OverflowObservations = registry.OverflowObservations.Select(item => new CoverageArtifactOverflowObservation(
                item.RunId, item.CurrentBytes, item.ObservedAtUtc)).ToArray()
        };
    }

    /// <summary>Acquires candidate authority outside a deletable Windows directory, using the private domain's fixed lock file.</summary>
    /// <param name="candidatePath">An existing archive or stage already selected by the caller's ownership checks.</param>
    /// <param name="exclusive">Whether the operation mutates the candidate.</param>
    /// <returns>A retained candidate lease; disposal never removes the domain lock file.</returns>
    internal CoverageArtifactOperationLease AcquireCandidateLease(string candidatePath, bool exclusive)
        => CoverageArtifactOperationLease.Acquire(candidatePath, exclusive, windowsLockRoot: RootPath);

    /// <summary>Applies or previews eligible archive expiry under the shared retention policy.</summary>
    /// <remarks>Apply reconciles absent, unpinned historical archive registrations before selecting candidates.
    /// Reconciliation changes metadata only, preserves current/pinned entries and active snapshot reservations,
    /// and records an explicit missing-archive receipt without reporting a new physical deletion.
    /// Before deleting a candidate, apply verifies every stored and expanded payload length and hash under
    /// its exclusive candidate lease and the same cumulative work budget. Corruption preserves the archive.</remarks>
    /// <param name="routineBudget">Optional invocation-wide maintenance budget; explicit maintenance has no deadline.</param>
    /// <param name="apply">False returns candidates without deleting them.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <param name="heldSourceLease">Optional live exclusive source lease owned by the calling session; reused only for its matching physical output, never disposed by maintenance.</param>
    /// <param name="onArchiveDeleted">Receives each run identifier immediately after physical deletion, even if later metadata persistence fails. The callback must not throw.</param>
    internal async Task<IReadOnlyList<string>> MaintainAsync(bool apply, CancellationToken cancellationToken, CoverageArtifactWorkBudget? routineBudget = null,
        Action<string>? onArchiveDeleted = null, CoverageArtifactOperationLease? heldSourceLease = null)
    {
        if (heldSourceLease is not null)
        {
            heldSourceLease.VerifyBinding();
            if (!heldSourceLease.IsExclusive) throw new ArgumentException("Recovery requires an exclusive source lease.", nameof(heldSourceLease));
        }
        if (apply) ThrowIfReadOnly();
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (!_initialized) return [];
        if (apply)
        {
            using (var metadata = CoverageArtifactOperationLease.Acquire(RootPath, true))
            {
                metadata.VerifyBinding();
                routineBudget?.Check(cancellationToken);
                using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
                RemoveAbandonedRegistryStage(root);
                ReconcileMissingArchives(root, cancellationToken, routineBudget);
            }
            await RecoverAbandonedSnapshotsAsync(cancellationToken, routineBudget, heldSourceLease).ConfigureAwait(false);
        }
        StoreRegistration[] registrations;
        HashSet<string> reservedRuns;
        using (var readLease = _readOnly ? null : CoverageArtifactOperationLease.Acquire(RootPath, exclusive: false))
        {
            readLease?.VerifyBinding();
            using var readRoot = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
            var registry = ReadRegistry(readRoot);
            registrations = registry.Registrations;
            reservedRuns = registry.Reservations.Select(item => item.RunId).ToHashSet(StringComparer.Ordinal);
        }
        var eligible = registrations.Where(item => item.Archived && !item.Current && !item.Pinned && !reservedRuns.Contains(item.RunId))
            .OrderBy(item => string.Equals(item.Outcome, "success", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(item => item.ArchivedAtUtc ?? item.ObservedAtUtc).ToList();
        // Current snapshots and explicit pins are protected categories, not pressure on the
        // eligible-history target. Registry metadata still consumes the shared history allowance.
        long metadataBytes;
        using (var metadataRoot = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!)
            metadataBytes = MetadataBytes(metadataRoot);
        var total = checked(eligible.Sum(item => item.ArchiveBytes) + metadataBytes);
        var remove = new List<StoreRegistration>();
        foreach (var candidate in eligible)
        {
            routineBudget?.Check(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var expired = _clock.GetUtcNow() - (candidate.ArchivedAtUtc ?? candidate.ObservedAtUtc) > TimeSpan.FromDays(Policy.HistoryMaxAgeDays);
            if (!expired && total <= Policy.HistoryMaxBytes) continue;
            remove.Add(candidate);
            total -= candidate.ArchiveBytes;
        }
        var removed = new List<string>();
        if (apply)
        {
            foreach (var candidate in remove)
            {
                routineBudget?.Check(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var archivePath = Path.Join(RootPath, ArchivesName, candidate.RunId);
                using var archiveLease = AcquireCandidateLease(archivePath, true);
                archiveLease.VerifyBinding();
                using var archive = CoverageRunOutputLease.AcquireArtifactDirectory(archivePath, false, true, allowWindowsRenameSharing: true)
                    ?? throw new IOException("The archive candidate disappeared before revalidation.");
                using (var metadataLease = CoverageArtifactOperationLease.Acquire(RootPath, exclusive: true))
                {
                    metadataLease.VerifyBinding();
                    using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
                    var current = ReadRegistry(root).Registrations.SingleOrDefault(item => item.RunId == candidate.RunId);
                    if (current is null || !current.Archived || current.Current || current.Pinned) continue;
                }
                var manifest = ReadManifest(archive);
                if (!manifest.Complete || manifest.RunId != candidate.RunId) continue;
                var expectedNames = manifest.Files.Select(file => file.PayloadId + ".gz")
                    .Append("manifest.json").Append(".appsurface-coverage-operation.lock").ToHashSet(StringComparer.Ordinal);
                if (archive.EnumerateArtifactEntries(CoverageArtifactLimits.MaximumFiles + 3)
                    .Any(entry => entry.IsDirectory || !expectedNames.Contains(entry.Name)))
                    throw new InvalidDataException("An archive contains unknown entries; preserve it for inspection.");
                await CoverageArtifactArchive.VerifyPayloadsAsync(archivePath, manifest, cancellationToken, routineBudget).ConfigureAwait(false);
                // Keep an expiry receipt in bounded registration metadata. The directory helper owns deletion authority.
                using var archives = CoverageRunOutputLease.AcquireArtifactDirectory(Path.Join(RootPath, ArchivesName), false, true)!;
                var archiveIdentity = archive.ArtifactDirectoryIdentity;
                archive.Dispose();
                archives.DeleteArtifactEntry(candidate.RunId, CoverageArtifactLimits.MaximumFiles + 3, archiveIdentity);
                onArchiveDeleted?.Invoke(candidate.RunId);
                using (var metadataLease = CoverageArtifactOperationLease.Acquire(RootPath, exclusive: true))
                {
                    metadataLease.VerifyBinding();
                    using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
                    var latest = ReadRegistry(root);
                    var updated = latest.Registrations.Select(item => item.RunId == candidate.RunId
                        ? item with { Archived = false, ArchiveBytes = 0, ObservedAtUtc = _clock.GetUtcNow() }
                        : item).ToArray();
                    var receipts = latest.ExpiryReceipts.Append(new ExpiryReceipt(candidate.RunId, candidate.Outcome,
                        candidate.ArchiveBytes, _clock.GetUtcNow(), "age-or-byte-policy"))
                        .Where(item => _clock.GetUtcNow() - item.ExpiredAtUtc <= TimeSpan.FromDays(CoverageArtifactLimits.ExpiryReceiptMaxAgeDays))
                        .OrderBy(item => item.ExpiredAtUtc).TakeLast(CoverageArtifactLimits.ExpiryReceiptsMaxEntries).ToArray();
                    while (JsonSerializer.SerializeToUtf8Bytes(receipts, JsonOptions).LongLength > CoverageArtifactLimits.ExpiryReceiptsMaxBytes)
                        receipts = receipts.Skip(1).ToArray();
                    PersistRegistry(root, latest with { Registrations = updated, ExpiryReceipts = receipts });
                }
                removed.Add(candidate.RunId);
            }
        }
        return apply ? removed : remove.Select(item => item.RunId).ToArray();
    }

    /// <summary>Finds current runs whose output directory was deleted or replaced, and optionally drops their registrations.</summary>
    /// <remarks>
    /// Without this, a run stays current until another run registers the same physical output, which cannot happen once
    /// that directory is deleted. The registry would then grow until it refuses every new run.
    /// A run is dropped only when its registered directory is no longer at the registered path and the nearest existing
    /// directory is on the same volume. Unreadable paths, unmounted volumes, archived or pinned runs, and runs with an
    /// active snapshot reservation are kept. Files are never deleted.
    /// Paths are checked without holding the domain lock. Each registration is checked again under the exclusive lock, so a
    /// run registered or archived in the meantime is kept.
    /// Apply also restores complete accounting once every overflow observation is older than
    /// <see cref="CoverageArtifactLimits.ExpiryReceiptMaxAgeDays"/> days.
    /// </remarks>
    /// <param name="apply">False returns the runs without changing the registry.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <param name="routineBudget">Optional shared budget. When it runs out, the runs found so far are used, oldest first.</param>
    /// <param name="beforeRemoval">Optional race seam after the path checks and before the exclusive lock; production omits it.</param>
    /// <returns>The identifiers of the dropped runs, or of the runs that apply would drop.</returns>
    internal IReadOnlyList<string> ForgetDeletedRuns(bool apply, CancellationToken cancellationToken,
        CoverageArtifactWorkBudget? routineBudget = null, Action? beforeRemoval = null)
    {
        if (apply) ThrowIfReadOnly();
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (!_initialized) return [];
        StoreRegistry observed;
        using (var readLease = _readOnly ? null : CoverageArtifactOperationLease.Acquire(RootPath, exclusive: false))
        {
            readLease?.VerifyBinding();
            using var readRoot = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
            observed = ReadRegistry(readRoot);
        }

        var deleted = new Dictionary<string, StoreRegistration>(StringComparer.Ordinal);
        var identities = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var item in ForgettableRuns(observed).OrderBy(item => item.ObservedAtUtc))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (routineBudget?.Remaining == TimeSpan.Zero) break;
            if (IsOutputDeleted(item, identities)) deleted.Add(item.RunId, item);
        }
        if (!apply) return deleted.Keys.ToArray();
        if (deleted.Count == 0 && !CanRestoreCompleteAccounting(observed)) return [];

        beforeRemoval?.Invoke();
        using var metadata = CoverageArtifactOperationLease.Acquire(RootPath, exclusive: true);
        metadata.VerifyBinding();
        using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
        var latest = ReadRegistry(root);
        var forgotten = ForgettableRuns(latest)
            .Where(item => deleted.TryGetValue(item.RunId, out var seen)
                && item.OutputIdentity == seen.OutputIdentity && item.ObservedAtUtc == seen.ObservedAtUtc)
            .Select(item => item.RunId).ToHashSet(StringComparer.Ordinal);
        var restoreAccounting = CanRestoreCompleteAccounting(latest);
        if (forgotten.Count == 0 && !restoreAccounting) return [];
        cancellationToken.ThrowIfCancellationRequested();
        var updated = latest with { Registrations = latest.Registrations.Where(item => !forgotten.Contains(item.RunId)).ToArray() };
        if (restoreAccounting) updated = updated with { OverflowObservations = [], IsComplete = true, IncompleteReason = null };
        PersistRegistry(root, updated);
        return forgotten.ToArray();
    }

    private static IEnumerable<StoreRegistration> ForgettableRuns(StoreRegistry registry)
    {
        var reserved = registry.Reservations.Select(item => item.RunId).ToHashSet(StringComparer.Ordinal);
        return registry.Registrations.Where(item => item.Current && !item.Archived && !item.Pinned && !reserved.Contains(item.RunId));
    }

    private bool CanRestoreCompleteAccounting(StoreRegistry registry) => !registry.IsComplete
        && registry.OverflowObservations.All(item =>
            _clock.GetUtcNow() - item.ObservedAtUtc > TimeSpan.FromDays(CoverageArtifactLimits.ExpiryReceiptMaxAgeDays));

    // An unmounted volume also makes a path look absent. The nearest existing directory is then on another volume,
    // so only a path that still leads to the registered volume proves that the directory was deleted or replaced.
    private static bool IsOutputDeleted(StoreRegistration item, Dictionary<string, string?> identities)
    {
        if (!Path.IsPathFullyQualified(item.OutputPath)) return false;
        try
        {
            for (var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.OutputPath)); path is not null; path = Path.GetDirectoryName(path))
            {
                if (!identities.TryGetValue(path, out var identity))
                {
                    using var directory = CoverageRunOutputLease.AcquireArtifactDirectory(path, false, false);
                    identity = directory?.ArtifactDirectoryIdentity;
                    identities.Add(path, identity);
                }
                if (identity is not null)
                    return identity != item.OutputIdentity && CoverageArtifactStoreFailure.IsSameVolume(item.OutputIdentity, identity);
            }
            return false;
        }
        catch (Exception exception) when (IsOptionalFailure(exception))
        {
            return false;
        }
    }

    // Missing entries grant metadata reconciliation only. Enumerate through the retained archives
    // parent so access errors, links and unexpected entries cannot be mistaken for absence.
    private void ReconcileMissingArchives(CoverageRunOutputLease root, CancellationToken token,
        CoverageArtifactWorkBudget? budget)
    {
        var registry = ReadRegistry(root);
        var candidates = registry.Registrations.Where(item => item.Archived && !item.Current && !item.Pinned
            && !registry.Reservations.Any(reservation => reservation.RunId == item.RunId)).ToArray();
        if (candidates.Length == 0) return;
        budget?.Check(token);
        token.ThrowIfCancellationRequested();
        using var archives = CoverageRunOutputLease.AcquireArtifactDirectory(Path.Join(RootPath, ArchivesName), false, true)
            ?? throw new DirectoryNotFoundException("The owned archive directory is missing.");
        var present = archives.EnumerateArtifactEntries(CoverageArtifactLimits.MaximumRegistrations + 1)
            .Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        var reconciled = candidates.Where(item => !present.Contains(item.RunId)).ToArray();
        if (reconciled.Length == 0) return;
        budget?.Check(token);
        token.ThrowIfCancellationRequested();
        archives.VerifyArtifactBinding();
        var ids = reconciled.Select(item => item.RunId).ToHashSet(StringComparer.Ordinal);
        var now = _clock.GetUtcNow();
        var receipts = registry.ExpiryReceipts.Concat(reconciled.Select(item =>
                new ExpiryReceipt(item.RunId, item.Outcome, item.ArchiveBytes, now, "archive-missing-reconciled")))
            .Where(item => now - item.ExpiredAtUtc <= TimeSpan.FromDays(CoverageArtifactLimits.ExpiryReceiptMaxAgeDays))
            .OrderBy(item => item.ExpiredAtUtc).TakeLast(CoverageArtifactLimits.ExpiryReceiptsMaxEntries).ToArray();
        while (JsonSerializer.SerializeToUtf8Bytes(receipts, JsonOptions).LongLength > CoverageArtifactLimits.ExpiryReceiptsMaxBytes)
            receipts = receipts.Skip(1).ToArray();
        PersistRegistry(root, registry with
        {
            Registrations = registry.Registrations.Select(item => ids.Contains(item.RunId)
                ? item with { Archived = false, ArchiveBytes = 0, ObservedAtUtc = now } : item).ToArray(),
            ExpiryReceipts = receipts
        });
    }

    private async Task RecoverAbandonedSnapshotsAsync(CancellationToken token, CoverageArtifactWorkBudget? budget,
        CoverageArtifactOperationLease? heldSourceLease)
    {
        StoreReservation[] reservations;
        StoreRegistration[] registrations;
        using (var metadata = CoverageArtifactOperationLease.Acquire(RootPath, false))
        {
            metadata.VerifyBinding();
            using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
            var state = ReadRegistry(root);
            reservations = state.Reservations;
            registrations = state.Registrations;
        }
        foreach (var reservation in reservations.OrderBy(item => item.RunId, StringComparer.Ordinal))
        {
            budget?.Check(token);
            token.ThrowIfCancellationRequested();
            var stageName = "run-" + reservation.Id;
            var stagePath = Path.Join(RootPath, StagingName, stageName);
            var archivePath = Path.Join(RootPath, ArchivesName, reservation.RunId);
            var registration = registrations.SingleOrDefault(item => item.RunId == reservation.RunId);
            if (registration is null) continue;

            if (Directory.Exists(archivePath) || File.Exists(archivePath))
            {
                await RecoverPublishedArchiveAsync(reservation, registration, archivePath, token, budget, heldSourceLease).ConfigureAwait(false);
                continue;
            }

            CoverageArtifactOperationLease? acquiredSource;
            try { acquiredSource = AcquireRecoverySource(registration, heldSourceLease); }
            catch (Exception exception) when (IsOptionalFailure(exception)) { continue; }
            using var ownedSource = acquiredSource;
            var sourceLease = acquiredSource ?? heldSourceLease!;
            sourceLease.VerifyBinding();
            if (sourceLease.PhysicalIdentity != registration.OutputIdentity) continue;
            if (GetDirectoryIdentity(registration.RepositoryPath) != registration.RepositoryIdentity) continue;
            if (!Directory.Exists(stagePath))
            {
                // The exclusive source lease excludes a live snapshot before stage creation.
                // Recheck all facts under metadata authority before releasing its reservation.
                using var metadata = CoverageArtifactOperationLease.Acquire(RootPath, true);
                metadata.VerifyBinding();
                using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
                var latest = ReadRegistry(root);
                var current = latest.Registrations.SingleOrDefault(item => item.RunId == reservation.RunId);
                if (current is null || current.OutputIdentity != sourceLease.PhysicalIdentity
                    || current.RepositoryIdentity != registration.RepositoryIdentity
                    || !latest.Reservations.Any(item => item == reservation)
                    || Directory.Exists(stagePath) || File.Exists(stagePath)
                    || Directory.Exists(archivePath) || File.Exists(archivePath)) continue;
                budget?.Check(token);
                token.ThrowIfCancellationRequested();
                PersistRegistry(root, latest with { Reservations = latest.Reservations.Where(item => item != reservation).ToArray() });
                continue;
            }
            CoverageArtifactOperationLease candidate;
            try { candidate = AcquireCandidateLease(stagePath, true); }
            catch (CoverageExecutionException) { continue; }
            using (candidate)
            using (var stage = CoverageRunOutputLease.AcquireArtifactDirectory(stagePath, false, true)!)
            {
                candidate.VerifyBinding();
                var entries = stage.EnumerateArtifactEntries(CoverageArtifactLimits.MaximumFiles + 3);
                if (entries.Any(entry => entry.IsDirectory || entry.Name != "manifest.json"
                    && entry.Name != ".appsurface-coverage-operation.lock"
                    && !(entry.Name.Length == 11 && entry.Name.EndsWith(".gz", StringComparison.Ordinal)
                        && entry.Name[..8].All(char.IsAsciiDigit)))) continue;
                var identity = stage.ArtifactDirectoryIdentity;
                stage.Dispose();
                using var metadata = CoverageArtifactOperationLease.Acquire(RootPath, true);
                metadata.VerifyBinding();
                using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
                var registry = ReadRegistry(root);
                var matchingReservations = registry.Reservations
                    .Where(item => item.Id == reservation.Id && item.RunId == reservation.RunId).ToArray();
                if (matchingReservations.Length != 1 || matchingReservations[0] != reservation) continue;
                budget?.Check(token);
                using var staging = CoverageRunOutputLease.AcquireArtifactDirectory(Path.Join(RootPath, StagingName), false, true)!;
                staging.DeleteArtifactEntry(stageName, CoverageArtifactLimits.MaximumFiles + 3, identity);
                PersistRegistry(root, registry with
                {
                    Reservations = registry.Reservations
                        .Where(item => item.Id != reservation.Id || item.RunId != reservation.RunId).ToArray()
                });
            }
        }
    }

    private async Task RecoverPublishedArchiveAsync(
        StoreReservation reservation,
        StoreRegistration registration,
        string archivePath,
        CancellationToken token,
        CoverageArtifactWorkBudget? budget,
        CoverageArtifactOperationLease? heldSourceLease)
    {
        CoverageArtifactOperationLease? acquiredSource;
        try { acquiredSource = AcquireRecoverySource(registration, heldSourceLease); }
        catch (Exception exception) when (IsOptionalFailure(exception)) { return; }
        using (acquiredSource)
        {
            var sourceLease = acquiredSource ?? heldSourceLease!;
            sourceLease.VerifyBinding();
            if (sourceLease.PhysicalIdentity != registration.OutputIdentity) return;
            try
            {
                if (GetDirectoryIdentity(registration.RepositoryPath) != registration.RepositoryIdentity) return;
            }
            catch (Exception exception) when (IsOptionalFailure(exception)) { return; }

            CoverageArtifactOperationLease archiveLease;
            try { archiveLease = AcquireCandidateLease(archivePath, true); }
            catch (Exception exception) when (IsOptionalFailure(exception)) { return; }
            using (archiveLease)
            using (var archive = CoverageRunOutputLease.AcquireArtifactDirectory(archivePath, false, true))
            {
                if (archive is null || archive.ArtifactDirectoryIdentity != archiveLease.PhysicalIdentity) return;
                try
                {
                    archiveLease.VerifyBinding();
                    var manifest = ReadManifest(archive);
                    if (manifest.RunId != reservation.RunId || !RegistrationMatchesManifest(registration, manifest)
                        || !ArchiveEntriesMatchManifest(archive, manifest)) return;

                    // Payload verification runs while only the source and archive candidate are leased.
                    // The store-wide metadata lock is acquired only after all archive bytes are verified.
                    await CoverageArtifactArchive.VerifyPayloadsAsync(archivePath, manifest, token, budget).ConfigureAwait(false);
                    archiveLease.VerifyBinding();
                    archive.VerifyArtifactBinding();
                    budget?.Check(token);
                    token.ThrowIfCancellationRequested();
                    var archiveBytes = DirectoryBytes(archivePath);

                    using var metadata = CoverageArtifactOperationLease.Acquire(RootPath, exclusive: true);
                    metadata.VerifyBinding();
                    using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
                    var registry = ReadRegistry(root);
                    var matchingReservations = registry.Reservations
                        .Where(item => item.Id == reservation.Id && item.RunId == reservation.RunId).ToArray();
                    if (matchingReservations.Length != 1 || matchingReservations[0] != reservation) return;
                    var current = registry.Registrations.SingleOrDefault(item => item.RunId == reservation.RunId);
                    if (current is null || current.Archived || !RegistrationMatchesManifest(current, manifest)
                        || current.OutputIdentity != sourceLease.PhysicalIdentity)
                        return;

                    var repositoryIdentity = GetDirectoryIdentity(current.RepositoryPath);
                    if (repositoryIdentity != current.RepositoryIdentity) return;
                    var updated = registry.Registrations.Select(item => item.RunId == reservation.RunId
                        ? item with
                        {
                            Archived = true,
                            Pinned = reservation.Pin ?? true,
                            ArchiveBytes = archiveBytes,
                            ArchivedAtUtc = manifest.ArchivedAtUtc,
                            ObservedAtUtc = _clock.GetUtcNow()
                        }
                        : item).ToArray();
                    PersistRegistry(root, registry with
                    {
                        Registrations = updated,
                        Reservations = registry.Reservations
                            .Where(item => item.Id != reservation.Id || item.RunId != reservation.RunId).ToArray()
                    });
                }
                catch (TimeoutException) when (budget is not null)
                {
                    throw;
                }
                catch (Exception exception) when (IsOptionalFailure(exception))
                {
                    // Corrupt, unknown, changed, or busy archives keep their reservation and bytes for inspection.
                }
            }
        }
    }

    private static CoverageArtifactOperationLease? AcquireRecoverySource(StoreRegistration registration,
        CoverageArtifactOperationLease? heldSourceLease)
    {
        if (heldSourceLease is not null && heldSourceLease.PhysicalIdentity == registration.OutputIdentity)
        {
            // MaintainAsync validates the immutable exclusive mode before recovery starts.
            // Recheck the live binding here, immediately before borrowing the authority.
            heldSourceLease.VerifyBinding();
            return null;
        }
        return CoverageArtifactOperationLease.Acquire(registration.OutputPath, exclusive: true);
    }

    private static bool RegistrationMatchesManifest(StoreRegistration registration, CoverageArtifactRunManifest manifest)
    {
        if (registration.RunId != manifest.RunId || registration.OutputIdentity != manifest.OutputIdentity
            || registration.RepositoryIdentity != manifest.RepositoryIdentity || registration.Outcome != manifest.Outcome
            || registration.CreatedAtUtc != manifest.CreatedAtUtc || registration.Version != manifest.Version
            || registration.Provenance != manifest.Provenance || registration.Inventory.Length != manifest.Files.Count)
            return false;
        for (var index = 0; index < registration.Inventory.Length; index++)
        {
            var original = registration.Inventory[index];
            var archived = manifest.Files[index];
            if (original.Path != archived.Path || original.Length != archived.OriginalLength
                || !original.Sha256.Equals(archived.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static bool ArchiveEntriesMatchManifest(CoverageRunOutputLease archive, CoverageArtifactRunManifest manifest)
    {
        var expectedNames = manifest.Files.Select(file => file.PayloadId + ".gz")
            .Append("manifest.json").ToHashSet(StringComparer.Ordinal);
        var entries = archive.EnumerateArtifactEntries(CoverageArtifactLimits.MaximumFiles + 3);
        return entries.Count(entry => entry.Name != ".appsurface-coverage-operation.lock") == expectedNames.Count
            && entries.All(entry => !entry.IsDirectory
                && (expectedNames.Contains(entry.Name) || entry.Name == ".appsurface-coverage-operation.lock"));
    }

    /// <summary>Changes pin state for a verified archived run.</summary>
    /// <param name="runId">The opaque N-format run identifier.</param>
    /// <param name="pin">True to pin; false to permit normal expiry.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    internal async Task PinAsync(string runId, bool pin, CancellationToken cancellationToken)
    {
        ThrowIfReadOnly();
        ValidateRunId(runId);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (pin)
        {
            CoverageArtifactCurrentRun? current;
            using (var readLease = CoverageArtifactOperationLease.Acquire(RootPath, exclusive: false))
            {
                readLease.VerifyBinding();
                using var readRoot = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
                var registration = ReadRegistry(readRoot).Registrations.SingleOrDefault(candidate => candidate.RunId == runId)
                    ?? throw new FileNotFoundException("The registered run does not exist.");
                current = registration.Current && !registration.Archived
                    ? ToCurrentRun(registration)
                    : null;
            }
            if (current is not null)
            {
                await PinCurrentAsync(current, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        var archivePath = Path.Join(RootPath, ArchivesName, runId);
        using var archiveLease = AcquireCandidateLease(archivePath, true);
        archiveLease.VerifyBinding();
        using var archive = CoverageRunOutputLease.AcquireArtifactDirectory(archivePath, false, true)
            ?? throw new FileNotFoundException("The verified archive does not exist.");
        var manifest = ReadManifest(archive);
        if (!manifest.Complete || manifest.RunId != runId) throw new InvalidDataException("The archive cannot be pinned because its manifest is incomplete.");
        await CoverageArtifactArchive.VerifyPayloadsAsync(archivePath, manifest, cancellationToken).ConfigureAwait(false);
        archiveLease.VerifyBinding();
        using var writeLease = CoverageArtifactOperationLease.Acquire(RootPath, exclusive: true);
        writeLease.VerifyBinding();
        using var writeRoot = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
        var registry = ReadRegistry(writeRoot);
        var item = registry.Registrations.SingleOrDefault(candidate => candidate.RunId == runId)
            ?? throw new FileNotFoundException("The registered run does not exist.");
        if (!item.Archived) throw new InvalidOperationException("A current run must be snapshotted successfully before it can be pinned.");
        PersistRegistry(writeRoot, registry with { Registrations = UpdatePin(registry.Registrations, runId, pin) });
        return;
    }

    private async Task PinCurrentAsync(CoverageArtifactCurrentRun current, CancellationToken cancellationToken)
    {
        await SnapshotAsync(current, pin: true, automatic: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Restores a verified archive into a fresh private output directory.</summary>
    /// <remarks>
    /// The destination is made absolute with <see cref="Path.GetFullPath(string)"/> and normalized with
    /// <see cref="Path.TrimEndingDirectorySeparator(string)"/> before checking existence or deriving its parent and final name.
    /// A trailing directory separator is accepted. The parent must already exist and pass safe traversal checks;
    /// an existing destination is never overwritten.
    /// </remarks>
    /// <param name="runId">The opaque N-format run identifier.</param>
    /// <param name="freshOutputPath">A new destination path that must not already exist.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <remarks>Normalizes the absolute destination and trailing directory separator before parent and no-overwrite checks.</remarks>
    internal async Task RestoreAsync(string runId, string freshOutputPath, CancellationToken cancellationToken)
    {
        ThrowIfReadOnly();
        ValidateRunId(runId);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        var outputPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(freshOutputPath));
        if (Directory.Exists(outputPath) || File.Exists(outputPath)) throw new IOException("Restore destination must not already exist.");
        var parentPath = Path.GetDirectoryName(outputPath)!;
        using var parent = CoverageRunOutputLease.AcquireArtifactDirectory(parentPath, false, false)
            ?? throw new IOException("Restore requires an existing safe parent directory.");
        var archivePath = Path.Join(RootPath, ArchivesName, runId);
        using var archiveLease = AcquireCandidateLease(archivePath, false);
        archiveLease.VerifyBinding();
        using var archive = CoverageRunOutputLease.AcquireArtifactDirectory(archivePath, false, true)
            ?? throw new FileNotFoundException("The verified archive does not exist.");
        using (var operation = CoverageArtifactOperationLease.Acquire(RootPath, exclusive: false))
        {
            operation.VerifyBinding();
            using var root = CoverageRunOutputLease.AcquireArtifactDirectory(RootPath, false, true)!;
            if (!ReadRegistry(root).Registrations.Any(item => item.RunId == runId && item.Archived))
                throw new InvalidDataException("The archive is not registered as complete.");
        }
        var manifest = ReadManifest(archive);
        if (!manifest.Complete || manifest.RunId != runId) throw new InvalidDataException("The archive is incomplete or mismatched.");
        var stageName = "restore-" + Guid.NewGuid().ToString("N");
        using var stage = parent.CreateArtifactDirectory(stageName);
        var stageIdentity = stage.ArtifactDirectoryIdentity;
        var published = false;
        try
        {
            await CoverageArtifactArchive.RestorePayloadsAsync(archive.ArtifactDirectoryPath, stage.ArtifactDirectoryPath,
                manifest, CoverageArtifactLimits.ExplicitExpandedMaxBytes, _clock, null, cancellationToken).ConfigureAwait(false);
            using (var receipt = stage.OpenArtifactFile("coverage-history.json", createNew: true))
                JsonSerializer.Serialize(receipt, new
                {
                    schemaVersion = 1,
                    runId,
                    historical = true,
                    restoredAtUtc = _clock.GetUtcNow(),
                    manifest.Provenance,
                    manifest.CreatedAtUtc,
                    manifest.Version,
                    manifest.Outcome,
                    manifest.Files
                });
            cancellationToken.ThrowIfCancellationRequested();
            stage.Dispose();
            archiveLease.VerifyBinding();
            parent.MoveArtifactEntry(stageName, parent, Path.GetFileName(outputPath), expectedSourceIdentity: stageIdentity);
            published = true;
        }
        finally
        {
            stage.Dispose();
            if (!published)
            {
                try { parent.DeleteArtifactEntry(stageName, CoverageArtifactLimits.MaximumFiles + 64, stageIdentity); }
                catch (Exception exception) when (IsOptionalFailure(exception))
                {
                    // Preserve a changed or unknown stage rather than following it during failure recovery.
                }
            }
        }
    }

    /// <summary>Releases store resources.</summary>
    public void Dispose() => _disposed = true;

    private static bool IsOptionalFailure(Exception exception) => exception is IOException or UnauthorizedAccessException
        or InvalidDataException or JsonException or PlatformNotSupportedException or TimeoutException or NotSupportedException
        or CoverageExecutionException;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
    private void ThrowIfReadOnly()
    {
        ThrowIfDisposed();
        if (_readOnly) throw new InvalidOperationException("This artifact store was opened read-only.");
    }

    /// <summary>Reads bounded schema-v1 ownership metadata; missing is distinguished from malformed bytes.</summary>
    private static StoreMarker? ReadMarker(CoverageRunOutputLease directory)
    {
        try { return ReadOptionalJson<StoreMarker>(directory, MarkerName, 4096); }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            throw CoverageArtifactStoreFailure.Invalid(CoverageArtifactStoreFailureKind.MarkerInvalid, exception);
        }
    }

    /// <summary>Requires the complete native identity; schema-v1 contains no independent remount continuity proof.</summary>
    private static void ValidateMarker(StoreMarker marker, string identity)
    {
        if (marker.SchemaVersion != 1)
            throw CoverageArtifactStoreFailure.Invalid(CoverageArtifactStoreFailureKind.MarkerSchemaUnsupported);
        if (string.IsNullOrWhiteSpace(marker.PhysicalIdentity))
            throw CoverageArtifactStoreFailure.Invalid(CoverageArtifactStoreFailureKind.MarkerInvalid);
        if (!string.Equals(marker.PhysicalIdentity, identity, StringComparison.Ordinal))
            throw CoverageArtifactStoreFailure.Invalid(CoverageArtifactStoreFailure.CompareIdentity(marker.PhysicalIdentity, identity));
    }

    private sealed record StoreMarker(int SchemaVersion, string PhysicalIdentity);
    private sealed record ExpiryReceipt(string RunId, string Outcome, long StoredBytes, DateTimeOffset ExpiredAtUtc, string Reason);
    private sealed record StoreRegistry(int SchemaVersion, StoreRegistration[] Registrations, StoreReservation[] Reservations,
        OverflowObservation[] OverflowObservations, bool IsComplete = true, string? IncompleteReason = null)
    {
        public ExpiryReceipt[] ExpiryReceipts { get; init; } = [];
        internal static StoreRegistry Empty { get; } = new(1, [], [], []);
    }
    private sealed record StoreReservation(string Id, string RunId, long Bytes, DateTimeOffset StartedAtUtc, bool? Pin = null);
    private sealed record OverflowObservation(string RunId, string OutputIdentity, long CurrentBytes, DateTimeOffset ObservedAtUtc);
    private sealed record StoreRegistration(
        string RunId, string OutputIdentity, string RepositoryIdentity, string OutputPath, string RepositoryPath,
        string Outcome, DateTimeOffset CreatedAtUtc, DateTimeOffset ObservedAtUtc, long CurrentBytes,
        string Version, CoverageArtifactProvenance? Provenance, CoverageArtifactInventoryEntry[] Inventory,
        bool Archived, bool Current, bool Pinned, long ArchiveBytes)
    {
        /// <summary>Gets the verified archive publication time, independent of later current-output observations.</summary>
        public DateTimeOffset? ArchivedAtUtc { get; init; }
    }

    private static void RejectBroadStoreRoot(string root)
    {
        var filesystemRoot = Path.GetPathRoot(root);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (root.Equals(filesystemRoot, comparison) || !string.IsNullOrWhiteSpace(home) && root.Equals(Path.GetFullPath(home), comparison))
            throw new IOException("A filesystem or user-home root cannot be used as an artifact domain.");
    }

    private static void EnsurePrivateChild(CoverageRunOutputLease root, string name)
    {
        var childPath = Path.Join(root.ArtifactDirectoryPath, name);
        if (Directory.Exists(childPath) || File.Exists(childPath))
        {
            using var child = CoverageRunOutputLease.AcquireArtifactDirectory(childPath, false, true)
                ?? throw new IOException("The private artifact child is unavailable.");
            return;
        }
        root.CreateArtifactDirectory(name).Dispose();
    }

    private static CoverageArtifactPolicy? ReadOptionalPolicy(CoverageRunOutputLease root)
    {
        using var stream = TryOpen(root, PolicyName);
        try { return stream is null ? null : CoverageArtifactPolicy.Read(stream); }
        catch (InvalidDataException exception)
        {
            throw CoverageArtifactStoreFailure.Invalid(CoverageArtifactStoreFailureKind.PolicyInvalid, exception);
        }
    }

    private static T? ReadOptionalJson<T>(CoverageRunOutputLease root, string name, long maximumBytes) where T : class
    {
        using var stream = TryOpen(root, name);
        if (stream is null) return null;
        try { return CoverageArtifactJson.Read<T>(stream, maximumBytes, JsonOptions); }
        catch (Exception exception) when (name == RegistryName && exception is InvalidDataException or JsonException)
        {
            throw CoverageArtifactStoreFailure.Invalid(CoverageArtifactStoreFailureKind.RegistryInvalid, exception);
        }
    }

    private static FileStream? TryOpen(CoverageRunOutputLease root, string name)
    {
        try { return root.OpenArtifactFile(name, createNew: false); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void WriteNewJson<T>(CoverageRunOutputLease root, string name, T value)
    {
        using var stream = root.OpenArtifactFile(name, createNew: true);
        JsonSerializer.Serialize(stream, value, JsonOptions);
        stream.Flush(true);
    }

    private static StoreRegistry ReadRegistry(CoverageRunOutputLease root)
    {
        try
        {
            var registry = ReadOptionalJson<StoreRegistry>(root, RegistryName, CoverageArtifactLimits.RegistryMaxBytes)
                ?? throw new InvalidDataException("The artifact registry is missing.");
            ValidateRegistry(registry);
            return registry;
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            throw CoverageArtifactStoreFailure.Invalid(CoverageArtifactStoreFailureKind.RegistryInvalid, exception);
        }
    }

    private static void ValidateRegistry(StoreRegistry registry)
    {
        if (registry.SchemaVersion != 1 || registry.Registrations is null || registry.Reservations is null
            || registry.OverflowObservations is null || registry.ExpiryReceipts is null
            || registry.ExpiryReceipts.Length > CoverageArtifactLimits.ExpiryReceiptsMaxEntries
            || JsonSerializer.SerializeToUtf8Bytes(registry.ExpiryReceipts, JsonOptions).LongLength > CoverageArtifactLimits.ExpiryReceiptsMaxBytes
            || registry.Registrations.Length > CoverageArtifactLimits.MaximumRegistrations
            || registry.Reservations.Length > CoverageArtifactLimits.MaximumOverflowObservations
            || registry.OverflowObservations.Length > CoverageArtifactLimits.MaximumOverflowObservations
            || registry.Reservations.Any(item => item is null || item.Bytes < 0 || item.Bytes > CoverageArtifactLimits.DomainStagingMaxBytes))
            throw new InvalidDataException("The artifact registry uses an unsupported schema or exceeds its registration bound.");
        if (registry.OverflowObservations.Any(item => item is null
                || !Guid.TryParseExact(item.RunId, "N", out _)
                || string.IsNullOrWhiteSpace(item.OutputIdentity) || item.CurrentBytes < 0)
            || registry.ExpiryReceipts.Any(item => item is null
                || !Guid.TryParseExact(item.RunId, "N", out _)
                || item.Outcome is not ("success" or "failed" or "interrupted")
                || item.StoredBytes < 0 || string.IsNullOrWhiteSpace(item.Reason)))
            throw new InvalidDataException("The artifact registry contains invalid observation or expiry receipt facts.");
        if (registry.Registrations.Any(item => item is null)
            || registry.Registrations.Select(item => item.RunId).Distinct(StringComparer.Ordinal).Count() != registry.Registrations.Length)
            throw new InvalidDataException("The artifact registry contains duplicate run identifiers.");
        foreach (var reservation in registry.Reservations)
        {
            if (!Guid.TryParseExact(reservation.Id, "N", out _) || !Guid.TryParseExact(reservation.RunId, "N", out _))
                throw new InvalidDataException("The artifact registry contains an invalid staging reservation.");
        }
        foreach (var item in registry.Registrations)
        {
            if (item is null || item.Inventory is null || item.OutputIdentity is null || item.RepositoryIdentity is null
                || item.OutputPath is null || item.RepositoryPath is null || item.Version is null
                || item.CurrentBytes < 0 || item.ArchiveBytes < 0
                || item.Outcome is not ("success" or "failed" or "interrupted"))
                throw new InvalidDataException("The artifact registry contains invalid registration facts.");
            ValidateRun(ToCurrentRun(item));
        }
    }

    private static CoverageArtifactPolicy DefaultPolicy()
        => CoverageArtifactPolicy.Read(new MemoryStream("{\"schemaVersion\":1}"u8.ToArray(), writable: false));

    private static void PersistRegistry(CoverageRunOutputLease root, StoreRegistry registry)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(registry, JsonOptions);
        if (bytes.Length > CoverageArtifactLimits.RegistryMaxBytes)
            throw new InvalidDataException("The artifact registry reached its bounded metadata capacity.");
        using var staging = CoverageRunOutputLease.AcquireArtifactDirectory(Path.Join(root.ArtifactDirectoryPath, StagingName), false, true)!;
        // Every caller holds the store's exclusive metadata lease. A single fixed slot
        // bounds crash remnants and cannot belong to a concurrently active publisher.
        RemoveAbandonedRegistryStage(root);
        string? stagedIdentity = null;
        try
        {
            using (var stream = staging.OpenArtifactFile(RegistryStageName, createNew: true))
            {
                stagedIdentity = CoverageRunOutputLease.GetArtifactObjectIdentity(stream.SafeFileHandle);
                stream.Write(bytes);
                stream.Flush(true);
            }
            staging.MoveArtifactEntry(RegistryStageName, root, RegistryName, replaceFile: true, expectedSourceIdentity: stagedIdentity);
            stagedIdentity = null;
        }
        finally
        {
            if (stagedIdentity is not null)
            {
                try { staging.DeleteArtifactEntry(RegistryStageName, 1, stagedIdentity); }
                catch (Exception exception) when (IsOptionalFailure(exception)) { }
            }
        }
    }

    private static void RemoveAbandonedRegistryStage(CoverageRunOutputLease root)
    {
        using var staging = CoverageRunOutputLease.AcquireArtifactDirectory(Path.Join(root.ArtifactDirectoryPath, StagingName), false, true)!;
        using var file = TryOpen(staging, RegistryStageName);
        if (file is null) return;
        if (file.Length > CoverageArtifactLimits.RegistryMaxBytes)
            throw new InvalidDataException("Registry staging exceeds its bounded publication slot; preserve it for inspection.");
        var identity = CoverageRunOutputLease.GetArtifactObjectIdentity(file.SafeFileHandle);
        file.Dispose();
        staging.DeleteArtifactEntry(RegistryStageName, 1, identity);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        MaxDepth = 16,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    private static CoverageArtifactRunManifest ReadManifest(CoverageRunOutputLease archive)
    {
        using var stream = archive.OpenArtifactFile("manifest.json", false);
        return CoverageArtifactArchive.ReadManifest(stream);
    }

    private static string GetDirectoryIdentity(string path)
    {
        using var directory = CoverageRunOutputLease.AcquireArtifactDirectory(Path.GetFullPath(path), false, false)
            ?? throw new DirectoryNotFoundException("A registered artifact directory is unavailable.");
        return directory.ArtifactDirectoryIdentity;
    }

    private static void ValidateRun(CoverageArtifactCurrentRun run)
    {
        ArgumentNullException.ThrowIfNull(run.ManifestBase);
        ArgumentNullException.ThrowIfNull(run.Inventory);
        if (run.ManifestBase.SchemaVersion != 1 || run.ManifestBase.Outcome is not ("success" or "failed" or "interrupted")
            || run.ManifestBase.Version is null || run.ManifestBase.Version.Length > 256)
            throw new InvalidDataException("Current-run metadata is unsupported or incomplete.");
        ValidateRunId(run.ManifestBase.RunId);
        if (run.Inventory.Count > CoverageArtifactLimits.MaximumFiles)
            throw new InvalidDataException("The current-run inventory exceeds its file limit.");
        if (JsonSerializer.SerializeToUtf8Bytes(run.Inventory, JsonOptions).LongLength > CoverageArtifactLimits.RunInventoryMaxBytes)
            throw new InvalidDataException("The current-run inventory exceeds its encoded size limit.");
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in run.Inventory)
        {
            if (item is null || item.Path is null || item.Sha256 is null || item.Length < 0
                || item.Sha256.Length != 64 || item.Sha256.Any(character => !Uri.IsHexDigit(character)))
                throw new InvalidDataException("The current-run inventory contains invalid file facts.");
            if (item.Path.Contains('\\')) throw new InvalidDataException("The current-run inventory path must be portable.");
            var relative = item.Path;
            if (relative.StartsWith('/') || relative.Split('/').Any(component => component is "" or "." or ".."))
                throw new InvalidDataException("The current-run inventory contains an unsafe relative path.");
            foreach (var component in relative.Split('/')) CoverageRunOutputLease.ValidateArtifactComponent(component);
            if (!paths.Add(relative)) throw new InvalidDataException("The current-run inventory contains duplicate paths.");
        }
    }

    private static void ValidateRunId(string runId)
    {
        if (runId is null || runId.Length != 32 || !Guid.TryParseExact(runId, "N", out _))
            throw new InvalidDataException("The run identifier must be a 32-character N-format GUID.");
    }

    private static StoreRegistration[] UpdatePin(StoreRegistration[] registrations, string runId, bool pin)
        => registrations.Select(item => item.RunId == runId ? item with { Pinned = pin } : item).ToArray();

    private static CoverageArtifactCurrentRun ToCurrentRun(StoreRegistration registration)
        => new(new CoverageArtifactRunManifest
        {
            RunId = registration.RunId,
            OutputIdentity = registration.OutputIdentity,
            RepositoryIdentity = registration.RepositoryIdentity,
            Outcome = registration.Outcome,
            CreatedAtUtc = registration.CreatedAtUtc,
            Version = registration.Version,
            Provenance = registration.Provenance,
        }, registration.Inventory, registration.OutputPath, registration.RepositoryPath);

    private static long DirectoryBytes(string path)
    {
        using var directory = CoverageRunOutputLease.AcquireArtifactDirectory(path, false, true)
            ?? throw new DirectoryNotFoundException("The published archive disappeared.");
        long total = 0;
        foreach (var entry in directory.EnumerateArtifactEntries(CoverageArtifactLimits.MaximumFiles + 2))
        {
            if (entry.IsDirectory) throw new InvalidDataException("Unexpected nested archive directory.");
            if (entry.Name == ".appsurface-coverage-operation.lock") continue;
            using var stream = directory.OpenArtifactFile(entry.Name, false);
            total = checked(total + stream.Length);
        }
        return total;
    }

    /// <summary>Counts bounded domain metadata, including the non-authoritative warning and inspection observations.</summary>
    private static long MetadataBytes(CoverageRunOutputLease root)
    {
        var total = root.EnumerateArtifactEntries(16)
            .Where(entry => !entry.IsDirectory && entry.Name != ".appsurface-coverage-operation.lock")
            .Sum(entry =>
            {
                if (entry.Name == CoverageArtifactOperationLease.CandidateLockFileName)
                    return root.ReadArtifactCoordinationFileLength(entry.Name);
                using var stream = root.OpenArtifactFile(entry.Name, false);
                return stream.Length;
            });
        using (var staging = CoverageRunOutputLease.AcquireArtifactDirectory(Path.Join(root.ArtifactDirectoryPath, StagingName), false, true)!)
        using (var registryStage = TryOpen(staging, RegistryStageName))
        {
            if (registryStage is not null)
            {
                if (registryStage.Length > CoverageArtifactLimits.RegistryMaxBytes)
                    throw new InvalidDataException("Registry staging exceeds its bounded publication slot; preserve it for inspection.");
                total = checked(total + registryStage.Length);
            }
        }
        foreach (var name in new[] { "warnings", "inspection" })
        {
            using var state = CoverageRunOutputLease.AcquireArtifactDirectory(Path.Join(root.ArtifactDirectoryPath, StagingName, name), false, true);
            if (state is null) continue;
            foreach (var entry in state.EnumerateArtifactEntries(4))
            {
                if (entry.IsDirectory || entry.Name == ".appsurface-coverage-operation.lock") continue;
                if (entry.Name != "state.json" && entry.Name != CoverageArtifactMetadataPublication.StagingName)
                    throw new InvalidDataException("Unknown observation metadata requires reconciliation.");
                using var stream = state.OpenArtifactFile(entry.Name, false);
                var maximum = name == "inspection" ? 64L * 1024 : CoverageArtifactLimits.WarningStateMaxBytes;
                if (stream.Length > maximum)
                    throw new InvalidDataException("Observation metadata exceeds its category byte limit.");
                total = checked(total + stream.Length);
            }
        }
        return total;
    }
}
