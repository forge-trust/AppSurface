using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.RepositoryTooling;
using static ForgeTrust.AppSurface.Evidence.Validation.RepositoryEvidenceOutputLayout;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Owns the default local validation scratch and publishes bounded-history results in the worktree.</summary>
internal static class LocalEvidenceOutput
{
    /// <summary>Tracks worktree cleanup and the callback's outcome for one execution or plan.</summary>
    /// <param name="packageRestoreCache">The private restore cache, or null for explicit output.</param>
    /// <param name="reuse">The previous-pass receipt for managed execution, or null for planning or explicit output.</param>
    internal sealed class ManagedRun(string? packageRestoreCache, LocalEvidenceReuse? reuse = null) : IDisposable
    {
        private bool _hostCleanupUnconfirmed;
        private IDisposable? _producerLease;

        /// <summary>Reserves the machine before invalidating a pass or starting fresh producers in either output mode.</summary>
        /// <param name="name">The OS object name shared by participating validators.</param>
        /// <param name="checkSpace">Whether a managed package build also needs a free-space check.</param>
        /// <exception cref="IOException">The machine is busy or safe admission could not be confirmed.</exception>
        internal void AdmitProducers(string name, bool checkSpace)
        {
            try
            {
                _producerLease = LocalEvidenceProducerGate.Acquire(name);
                RequireProducerCapacity(checkSpace);
            }
            catch (IOException)
            {
                Deferred = true;
                throw;
            }
        }

        /// <summary>Releases the machine slot once all output and cleanup handling has finished.</summary>
        public void Dispose() => _producerLease?.Dispose();

        /// <summary>Gets or sets the managed journal. Explicit caller-owned output does not participate.</summary>
        internal LocalEvidenceLifecycle? Journal { get; set; }

        /// <summary>Gets the prior managed workspace inventory, or null for an incomplete scan.</summary>
        internal long? RetainedBytes { get; init; } = 0;

        /// <summary>Defers fresh producers when retained data already occupies a full run's budget.</summary>
        /// <remarks>Only checked after reuse. A deferred run has produced a plan but no proof or package.</remarks>
        /// <param name="checkSpace">Whether to check available space before the next storage-intensive stage.</param>
        /// <param name="readAvailableBytes">Optional volume reader for deterministic admission tests.</param>
        internal void RequireProducerCapacity(bool checkSpace, Func<string, long>? readAvailableBytes = null)
        {
            if (PackageRestoreCache is null) return;
            if (RetainedBytes is null or >= LocalEvidenceDiskBudget.EstimatedRunBytes)
            {
                Deferred = true;
                throw LocalEvidenceDiskBudget.Refuse("Review retained local evidence before starting another managed run. " +
                    "The worktree has at least 2.5 GiB of logical scratch or the inventory is incomplete. " +
                    "Use local-plan to list retained paths. Keep all unverified evidence.");
            }
            if (!checkSpace) return;
            try
            {
                LocalEvidenceDiskBudget.RequireAvailableSpace(Path.GetDirectoryName(PackageRestoreCache)!, readAvailableBytes);
            }
            catch (IOException)
            {
                Deferred = true;
                throw;
            }
        }

        /// <summary>Checks space again after packing. A refusal now leaves the candidate and its log intact.</summary>
        /// <param name="output">The future proof directory on the managed volume.</param>
        /// <param name="scratchParent">The native host's scratch parent, potentially on another volume.</param>
        /// <param name="readAvailableBytes">Optional volume reader for deterministic tests.</param>
        internal void RecheckAfterPack(string output, string scratchParent, Func<string, long>? readAvailableBytes = null)
        {
            try
            {
                LocalEvidenceDiskBudget.RequireAvailableSpace(output, readAvailableBytes);
                LocalEvidenceDiskBudget.RequireAvailableSpace(scratchParent, readAvailableBytes);
            }
            catch (IOException)
            {
                RetainCandidate = true;
                throw;
            }
        }

        /// <summary>Gets whether storage admission failed after the package and build log were produced.</summary>
        internal bool RetainCandidate { get; private set; }

        /// <summary>Gets whether a planning-only admission failure occurred before any producer ran.</summary>
        internal bool Deferred { get; private set; }

        /// <summary>Gets the private package-gate restore cache when output is managed.</summary>
        internal string? PackageRestoreCache { get; } = packageRestoreCache;

        /// <summary>Gets the previous-pass receipt and archive when this is a managed execution.</summary>
        internal LocalEvidenceReuse? Reuse { get; } = reuse;

        /// <summary>Gets the tracker for command cleanup, including nested source checks.</summary>
        internal RepositoryCommandSettlement Settlement { get; } = new();

        /// <summary>Gets whether started commands and the evidence host have confirmed cleanup.</summary>
        internal bool CleanupUnconfirmed => _hostCleanupUnconfirmed || Settlement.HasUnconfirmedCleanup;

        /// <summary>Records that host execution must report cleanup before publishing a result.</summary>
        internal void BeginHostExecution()
        {
            _hostCleanupUnconfirmed = true;
            Journal?.Record("host-started", cleanupUnconfirmed: true);
        }

        /// <summary>Records whether the host confirmed cleanup.</summary>
        internal void RecordHostCleanup(bool completed)
        {
            _hostCleanupUnconfirmed = !completed;
            Journal?.Record("host-returned", CleanupUnconfirmed);
        }

        /// <summary>Gets the callback's outcome, even if clearing the retry marker subsequently fails.</summary>
        internal RunOutcome? Outcome { get; private set; }

        /// <summary>Runs the callback under the pending cleanup marker owned by this invocation.</summary>
        /// <remarks>Planning may proceed with an earlier marker. Only the invocation that created it can clear it, including when writing it fails before the callback starts.</remarks>
        /// <param name="output">The output path recorded in the marker and passed to the callback.</param>
        /// <param name="pending">The worktree's cleanup marker path. The caller must hold the worktree lock.</param>
        /// <param name="operation">The local operation used to check whether the outcome includes a manifest.</param>
        /// <param name="run">The callback that performs the operation and reports its outcome.</param>
        internal async Task<RunOutcome> RunWithRetryGuardAsync(string output, string pending, string operation,
            Func<string, ManagedRun, Task<RunOutcome>> run)
        {
            var ownsMarker = false;
            RunOutcome outcome;
            try
            {
                if (!Path.Exists(pending))
                {
                    using var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    ownsMarker = true;
                    using var writer = new StreamWriter(stream);
                    writer.WriteLine(output);
                }

                outcome = await run(output, this)
                    ?? throw new InvalidOperationException("Local evidence did not report an outcome.");
                Outcome = outcome;
                if (CleanupUnconfirmed)
                    throw new InvalidOperationException("Local evidence cleanup could not be confirmed.");
                if (outcome.Publication is { } publication && (operation == "local") != (publication.Manifest is not null))
                    throw new InvalidOperationException("Local evidence reported an outcome for a different operation.");
            }
            catch (Exception failure) when (failure is not OutOfMemoryException and not StackOverflowException)
            {
                Settlement.Observe(failure);
                if (ownsMarker && !CleanupUnconfirmed)
                {
                    try { File.Delete(pending); }
                    catch (Exception markerFailure) when (markerFailure is IOException or UnauthorizedAccessException)
                    {
                        RepositoryEvidenceOutputMessages.ReportFileFailure(
                            $"Could not clear the local evidence cleanup marker at {pending}: {markerFailure.Message}");
                    }
                }
                throw;
            }

            if (ownsMarker && !CleanupUnconfirmed)
                File.Delete(pending);
            return outcome;
        }
    }

    /// <summary>Describes a successful invocation with no changes, a plan, or finalized proof. Failures propagate as exceptions.</summary>
    internal sealed class RunOutcome
    {
        private RunOutcome(LocalEvidenceArchive.Publication? publication = null, string? reusableInputDigest = null, bool reusedPass = false)
        {
            Publication = publication;
            ReusableInputDigest = reusableInputDigest;
            ReusedPass = reusedPass;
        }

        /// <summary>Gets the archive inputs for a completed plan or execution.</summary>
        internal LocalEvidenceArchive.Publication? Publication { get; }

        /// <summary>Gets the confirmed identity eligible for reuse after successful publication.</summary>
        internal string? ReusableInputDigest { get; }

        /// <summary>Gets whether the original proof was reused without producer execution.</summary>
        internal bool ReusedPass { get; }

        /// <summary>Completes a managed execution using its retained verified archive without replacing it.</summary>
        internal static RunOutcome Reused { get; } = new(reusedPass: true);

        /// <summary>Completes a run with an empty change inventory without replacing any archive.</summary>
        internal static RunOutcome NoChanges { get; } = new();

        /// <summary>Completes planning with the canonical plan, original policy, and changed-path inventory.</summary>
        /// <param name="plan">The plan produced for this invocation.</param>
        /// <param name="replayInputs">The original policy, changed-path inventory, and source record identities.</param>
        internal static RunOutcome Planned(EvidencePlan plan, LocalEvidenceArchive.ReplayInputs replayInputs) =>
            new(LocalEvidenceArchive.Publication.Capture(plan, replayInputs, manifest: null));

        /// <summary>Completes execution with the replay inputs, finalized manifest, and its declared artifacts.</summary>
        /// <param name="plan">The plan used for the execution.</param>
        /// <param name="replayInputs">The original policy, changed-path inventory, and source record identities.</param>
        /// <param name="manifest">The verified and finalized execution manifest.</param>
        /// <param name="reusableInputDigest">The confirmed execution identity, if reusable.</param>
        internal static RunOutcome Executed(EvidencePlan plan, LocalEvidenceArchive.ReplayInputs replayInputs,
            EvidenceManifest manifest, string? reusableInputDigest = null)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            return new(LocalEvidenceArchive.Publication.Capture(plan, replayInputs, manifest), reusableInputDigest);
        }
    }

    /// <summary>Runs local evidence under the worktree lock using managed scratch or caller-owned output.</summary>
    /// <remarks>Planning and execution share the worktree lock in both output modes. A pending cleanup marker blocks only execution.</remarks>
    /// <param name="repository">The worktree that owns the managed output.</param>
    /// <param name="operation">The local execution or planning operation.</param>
    /// <param name="gitDirectory">The worktree-specific Git metadata directory.</param>
    /// <param name="run">Receives fresh scratch and cleanup tracking and returns the explicit run outcome.</param>
    /// <param name="explicitOutput">The caller's fresh unpacked output directory, if supplied.</param>
    /// <param name="cancellationToken">Cancels managed success publication before the verified archive replaces its predecessor.</param>
    internal static async Task<int> RunAsync(string repository, string operation, string gitDirectory,
        Func<string, ManagedRun, Task<RunOutcome>> run, string? explicitOutput = null, CancellationToken cancellationToken = default)
    {
        var control = RequireDirectory(PathUtils.PathUnder(gitDirectory, "appsurface-local-evidence"));
        var lockPath = PathUtils.PathUnder(control, "run.lock");
        RequirePlainPath(lockPath);
        using var lease = Acquire(lockPath);
        var pending = PathUtils.PathUnder(control, "run.pending-cleanup");
        RequirePlainPath(pending);
        if (operation == "local" && Path.Exists(pending))
        {
            var message = "Local evidence execution is blocked because a previous run may still have active commands. " +
                $"After confirming its processes have stopped, remove the cleanup marker at {pending} and retry.";
            RepositoryEvidenceOutputMessages.ReportFileFailure(message);
            throw new InvalidOperationException(message);
        }

        return explicitOutput is not null
            ? await RunExplicitOutputAsync(explicitOutput, pending, operation, run)
            : await RunManagedOutputAsync(repository, operation, control, pending, run, cancellationToken);
    }

    private static async Task<int> RunExplicitOutputAsync(string output, string pending, string operation,
        Func<string, ManagedRun, Task<RunOutcome>> run)
    {
        using var state = new ManagedRun(null);
        var outcome = await state.RunWithRetryGuardAsync(output, pending, operation, run);
        if (outcome.Publication?.Manifest is { } manifest)
        {
            var summary = PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ProofDirectoryName,
                RepositoryEvidenceOutputLayout.SummaryFileName);
            await RepositoryEvidenceOutputMessages.AppendSummaryBestEffortAsync(summary,
                RepositoryEvidenceOutputMessages.CompletedSummaryNote(manifest));
        }
        ReportGateSuccess(outcome);
        return 0;
    }

    private static async Task<int> RunManagedOutputAsync(string repository, string operation, string control, string pending,
        Func<string, ManagedRun, Task<RunOutcome>> run, CancellationToken cancellationToken)
    {
        var root = repository;
        foreach (var segment in LocalManagedDirectory.Split('/'))
            root = RequireDirectory(PathUtils.PathUnder(root, segment));

        // Package discovery excludes the validator-owned scratch directory.
        var scratch = RequireDirectory(PathUtils.PathUnder(root, RepositoryPackageProjectPaths.LocalEvidenceScratchName));
        var packageCache = PathUtils.PathUnder(scratch, "package-restore");
        RequirePlainPath(packageCache);
        var retained = LocalEvidenceLifecycle.Inspect(scratch);
        var workspace = EvidenceWorkspace.Create(scratch);
        var output = workspace.GetPath("run");
        var archivePrefix = operation == "local-plan"
            ? LocalEvidenceArchive.PlanArchivePrefix
            : LocalEvidenceArchive.ExecutionArchivePrefix;
        var publisher = new LocalEvidenceArchive(workspace, output, root, archivePrefix);
        var reuse = operation == "local"
            ? new LocalEvidenceReuse(control, publisher.SuccessfulArchivePath)
            : null;
        LocalEvidenceLifecycle? journal = null;
        using var state = new ManagedRun(packageCache, reuse) { RetainedBytes = retained };
        var cleanup = false;
        var runFailed = false;
        var archivePublished = false;
        RunOutcome outcome;

        try
        {
            try
            {
                journal = LocalEvidenceLifecycle.Start(control, workspace.RootPath, operation);
                state.Journal = journal;
                RepositoryEvidenceOutputMessages.AnnounceBestEffort("Local evidence scratch: " + output);
                outcome = await state.RunWithRetryGuardAsync(output, pending, operation, run);
                journal.Record("settled");
                if (outcome.Publication is { } publication)
                {
                    var inputDigest = outcome.ReusableInputDigest;
                    var archiveDigest = await publisher.PublishSuccessAsync(publication, inputDigest is not null, cancellationToken);
                    archivePublished = true;
                    journal.Record("published", archiveDigest: archiveDigest);
                    if (reuse is not null && inputDigest is not null && archiveDigest is not null)
                        reuse.RecordSuccess(inputDigest, archiveDigest);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                runFailed = true;
                journal?.Record(exception is OperationCanceledException ? "cancelled" : "failed", state.CleanupUnconfirmed);
                try
                {
                    // Admission refusals produce no execution evidence. Preserve the earlier failure ZIP.
                    if (!state.Deferred && Directory.Exists(output))
                    {
                        publisher.PublishDiagnostic($"Failed: {exception.GetType().Name}: {exception.Message}",
                            finalized: state.Outcome?.Publication?.Manifest is not null,
                            cancelled: exception is OperationCanceledException);
                        journal?.Record("diagnostics-published", state.CleanupUnconfirmed);
                    }
                    cleanup = !state.CleanupUnconfirmed && !state.RetainCandidate && await CanCleanFailedRunAsync(output);
                }
                catch (Exception archiveFailure) when (archiveFailure is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    RepositoryEvidenceOutputMessages.ReportFileFailure(
                        $"Could not retain the failed local evidence: {archiveFailure.Message}");
                }

                throw;
            }

            cleanup = true;
        }
        finally
        {
            using var currentJournal = journal;
            if (!cleanup)
            {
                workspace.ReleaseOwnership();
                journal?.Record("retained", state.CleanupUnconfirmed);
                RepositoryEvidenceOutputMessages.ReportFileFailure(
                    "Local evidence scratch retained for inspection: " + workspace.RootPath);
            }
            else
            {
                try
                {
                    journal?.Record("disposing");
                    await workspace.DisposeAsync();
                    journal?.MarkRemoved();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    workspace.ReleaseOwnership();
                    journal?.Record("disposal-failed", state.CleanupUnconfirmed);
                    if (!runFailed && !archivePublished) throw;
                    RepositoryEvidenceOutputMessages.ReportFileFailure(
                        $"Could not remove local evidence scratch at {workspace.RootPath}: {exception.Message}");
                }
            }
        }

        if (outcome.ReusedPass)
        {
            RepositoryEvidenceOutputMessages.AnnounceBestEffort("Local evidence output: " + publisher.SuccessfulArchivePath);
            RepositoryEvidenceOutputMessages.AnnounceBestEffort(
                "Local evidence gate reused the verified pass for unchanged inputs. This proof covers the current OS. CI requires its native matrix.");
        }
        else
        {
            ReportGateSuccess(outcome);
        }

        return 0;
    }

    private static void ReportGateSuccess(RunOutcome outcome)
    {
        if (outcome.Publication?.Manifest is { } manifest)
            RepositoryEvidenceOutputMessages.AnnounceBestEffort($"Local evidence gate passed: {manifest.ClaimKind}. This run covers the current OS; CI requires its native matrix.");
    }

    private static async Task<bool> CanCleanFailedRunAsync(string output)
    {
        var proof = PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ProofDirectoryName);
        if (!Directory.Exists(proof))
            return true;
        var manifest = PathUtils.PathUnder(proof, RepositoryEvidenceOutputLayout.ManifestFileName);
        if (!File.Exists(manifest))
            return false;
        try
        {
            // Cleanup still needs this result if the run ended through cancellation.
            await using var input = File.OpenRead(manifest);
            var result = await EvidenceCanonicalJson.DeserializeAsync<EvidenceManifest>(input);
            return result.Metrics.CleanupCompleted;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static FileStream Acquire(string path)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            RepositoryEvidenceOutputMessages.ReportFileFailure(
                "Could not lock local evidence output. Wait for the other local validation in this worktree to finish.");
            throw;
        }
    }

    private static string RequireDirectory(string path)
    {
        RequirePlainPath(path);
        Directory.CreateDirectory(path);
        RequirePlainPath(path);
        return path;
    }
}
