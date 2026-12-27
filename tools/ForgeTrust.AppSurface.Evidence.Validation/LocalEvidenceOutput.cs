using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;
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
        private bool _cleanupUnconfirmed;
        private bool _settled;
        private LocalEvidenceProducerGate.Reservation? _producerLease;
        private RetryMarker? _marker;
        private string? _pending;
        private string? _output;

        /// <summary>Gets the retained caller output claim, when explicit output was requested.</summary>
        internal LocalEvidenceOutputClaim? OutputClaim { get; private set; }

        /// <summary>Claims a caller-owned path after input validation and before the very first plan write.</summary>
        /// <param name="output">Fresh output path. The claim lasts through final output handling.</param>
        internal void ClaimOutput(string output) => OutputClaim = LocalEvidenceOutputClaim.Create(output);

        /// <summary>Gets or sets the reader used for local disk checks in tests.</summary>
        internal Func<string, long>? ReadAvailableBytes { get; init; }

        /// <summary>Gets the current managed workspace, if this invocation owns one.</summary>
        internal EvidenceWorkspace? Workspace { get; init; }

        /// <summary>Rescans retained scratch after waiting while validating the current workspace's identity.</summary>
        internal void RecheckRetained()
        {
            if (Workspace is null) return;
            var scratch = Path.GetDirectoryName(Workspace.RootPath)!;
            RequireRetainedCapacity(LocalEvidenceLifecycle.Inspect(scratch, Workspace));
        }

        /// <summary>Obtains a slot while the worktree is idle, then restores protection before any command.</summary>
        /// <param name="name">The shared queue directory.</param>
        /// <param name="volumes">All paths whose volumes production may use.</param>
        /// <param name="token">Cancels the wait.</param>
        /// <param name="report">Optional queue status sink.</param>
        /// <param name="reservedBytes">Incoming allowance determined before acquiring the queue lock.</param>
        /// <returns>The reservation owned by this run until cleanup.</returns>
        internal async Task<LocalEvidenceProducerGate.Reservation> AdmitProducersAsync(string name, IReadOnlyList<string> volumes,
            CancellationToken token, Action<string>? report = null, long reservedBytes = LocalEvidenceDiskBudget.ColdBytes)
        {
            if (Workspace is not null) RequireRetainedCapacity(RetainedBytes);
            if (_pending is null || _marker is null)
                throw new InvalidOperationException("Local evidence has no owned cleanup marker to suspend.");
            if (CleanupUnconfirmed)
                throw new InvalidOperationException("Local evidence cleanup is unconfirmed. Inspect the worktree before retrying.");
            _marker.Remove();
            _marker = null;
            _producerLease = await LocalEvidenceProducerGate.AcquireAsync(name, volumes, token, ReadAvailableBytes,
                report: report, reservedBytes: reservedBytes);
            token.ThrowIfCancellationRequested();
            try { _marker = RetryMarker.Create(_pending, _output!); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                RepositoryEvidenceOutputMessages.ReportFileFailure(
                    $"Could not restore the local validation guard at {_pending}. Inspect the checkout and its running commands before retrying.");
                throw;
            }
            return _producerLease;
        }

        /// <summary>Marks all earlier work as preparation so failures preserve prior published evidence.</summary>
        internal void BeginPreparation() => Deferred = true;

        /// <summary>Marks the start of fresh production after all admission checks have succeeded.</summary>
        /// <param name="token">Cancels before invalidation.</param>
        internal void BeginProduction(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (CleanupUnconfirmed)
                throw new InvalidOperationException("Local evidence cleanup could not be confirmed.");
            (_marker ?? throw new InvalidOperationException("No active local evidence cleanup marker.")).Verify();
            Reuse?.CommitFresh(token);
            Deferred = false;
        }

        /// <summary>On failure, report cleanup errors without replacing the original exception or cancellation.</summary>
        public void Dispose()
        {
            try { Settle(); }
            catch (IOException error) when (RepositoryEvidenceOutputMessages.IsReportedRefusal(error))
            {
                // The queue already reported the failure and the affected reservation.
            }
        }

        /// <summary>Closes the marker and settles the grant once. Call before announcing success so a release failure propagates.</summary>
        internal void Settle()
        {
            if (_settled) return;
            _settled = true;
            try
            {
                if (!CleanupUnconfirmed)
                {
                    try { _marker?.Remove(); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        RepositoryEvidenceOutputMessages.ReportFileFailure(
                            $"Could not clear the local evidence cleanup marker at {_pending}: {error.Message}");
                    }
                }
            }
            finally
            {
                _marker?.Dispose();
                if (CleanupUnconfirmed && _producerLease is { } uncertain)
                {
                    uncertain.Retain();
                    RepositoryEvidenceOutputMessages.ReportFileFailure(
                        $"Local evidence cleanup is unconfirmed. Inspect slot {uncertain.Slot}, owner {uncertain.Owner:N} before local-recover.");
                }
                try { OutputClaim?.Dispose(); }
                finally { _producerLease?.Dispose(); }
            }
        }

        /// <summary>Gets or sets the managed journal. Explicit caller-owned output does not participate.</summary>
        internal LocalEvidenceLifecycle? Journal { get; set; }

        /// <summary>Records a managed phase with the current host and child settlement state.</summary>
        /// <param name="phase">Lifecycle event. The explicit output path has no managed journal.</param>
        /// <param name="commandPending">Set before dispatching a command that has yet to report settlement.</param>
        internal void RecordPhase(string phase, bool commandPending = false) =>
            Journal?.Record(phase, commandPending || CleanupUnconfirmed);

        /// <summary>Gets the prior managed workspace inventory, or null for an incomplete scan.</summary>
        internal long? RetainedBytes { get; init; } = 0;

        /// <summary>Rejects an incomplete managed inventory or retained logical bytes at the separate backlog limit.</summary>
        /// <param name="retained">Aggregate logical file lengths, or null for incomplete inventory.</param>
        internal void RequireRetainedCapacity(long? retained)
        {
            if (retained is null or >= LocalEvidenceDiskBudget.RetainedLimit)
            {
                Deferred = true;
                throw RepositoryEvidenceOutputMessages.ReportRefusal("Review retained local evidence before starting another managed run. " +
                    "The worktree has at least 2.5 GiB of logical scratch or the inventory is incomplete. " +
                    "Use task evidence:plan to list retained paths. Keep all unverified evidence.");
            }
        }

        /// <summary>Checks space again after packing. A refusal now leaves the candidate and its log intact.</summary>
        /// <param name="output">The proof directory on the managed or explicit output volume.</param>
        /// <param name="scratchParent">The native host's scratch parent, potentially on another volume.</param>
        /// <param name="readAvailableBytes">Optional volume reader for deterministic tests.</param>
        internal void RecheckAfterPack(string output, string scratchParent, Func<string, long>? readAvailableBytes = null)
        {
            try
            {
                var budget = _producerLease?.Budget ?? new LocalEvidenceDiskBudget([], LocalEvidenceDiskBudget.ColdBytes);
                budget.RequireHostSpace(output, scratchParent, readAvailableBytes ?? ReadAvailableBytes);
            }
            catch (IOException)
            {
                RetainCandidate = true;
                throw;
            }
        }

        /// <summary>Gets whether storage admission failed after the package and build log were produced.</summary>
        internal bool RetainCandidate { get; private set; }

        /// <summary>Gets whether this execution is still preparing, with prior diagnostics protected.</summary>
        internal bool Deferred { get; private set; }

        /// <summary>Gets the private package-gate restore cache when output is managed.</summary>
        internal string? PackageRestoreCache { get; } = packageRestoreCache;

        /// <summary>Gets the previous-pass receipt and archive when this is a managed execution.</summary>
        internal LocalEvidenceReuse? Reuse { get; } = reuse;

        /// <summary>Gets the tracker for command cleanup, including nested source checks.</summary>
        internal RepositoryCommandSettlement Settlement { get; } = new();

        /// <summary>Gets whether started commands and the evidence host have confirmed cleanup.</summary>
        internal bool CleanupUnconfirmed => _hostCleanupUnconfirmed || _cleanupUnconfirmed || Settlement.HasUnconfirmedCleanup;

        /// <summary>Records that host execution must report cleanup before publishing a result.</summary>
        internal void BeginHostExecution()
        {
            _hostCleanupUnconfirmed = true;
            RecordPhase("host-started");
        }

        /// <summary>Records whether the host confirmed cleanup.</summary>
        internal void RecordHostCleanup(bool completed)
        {
            _hostCleanupUnconfirmed = !completed;
            if (!completed) _cleanupUnconfirmed = true;
            RecordPhase("host-returned");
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
            _pending = pending;
            _output = output;
            RunOutcome outcome;
            try
            {
                if (!Path.Exists(pending))
                    _marker = RetryMarker.Create(pending, output);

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
                if (Deferred && _producerLease is not null && _marker is not null
                    && failure is not OperationCanceledException && !RepositoryEvidenceOutputMessages.IsReportedRefusal(failure))
                    RepositoryEvidenceOutputMessages.ReportFileFailure(
                        "Could not verify the checkout, inputs or plan after admission. Check the requested base and current files, " +
                        "then rerun task evidence." + (OutputClaim is null ? "" : " Use a fresh --output directory."));
                throw;
            }

            return outcome;
        }

        /// <summary>Retains the identity of this invocation's cleanup marker across the idle transition.</summary>
        private sealed class RetryMarker(string path, FileStream stream, CoverageArtifactObjectState original) : IDisposable
        {
            /// <summary>Creates a new marker without replacing any existing guard.</summary>
            internal static RetryMarker Create(string path, string output)
            {
                RepositoryEvidenceOutputLayout.RequirePlainPath(path);
                var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                try
                {
                    using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false, true), 1024, leaveOpen: true))
                        writer.WriteLine(output);
                    stream.Flush(flushToDisk: true);
                    return new RetryMarker(path, stream, CoverageRunOutputLease.GetArtifactObjectState(stream.SafeFileHandle));
                }
                catch
                {
                    try { new RetryMarker(path, stream, CoverageRunOutputLease.GetArtifactObjectState(stream.SafeFileHandle)).Remove(); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        RepositoryEvidenceOutputMessages.ReportFileFailure(
                            $"Could not clear the local evidence cleanup marker at {path}: {error.Message}");
                    }
                    finally { stream.Dispose(); }
                    throw;
                }
            }

            /// <summary>Requires the original, unmodified marker at its worktree path.</summary>
            internal void Verify()
            {
                RepositoryEvidenceOutputLayout.RequirePlainPath(path);
                using var named = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (CoverageRunOutputLease.GetArtifactObjectState(named.SafeFileHandle) != original)
                    throw new IOException("Local evidence cleanup marker was changed or replaced: " + path);
            }

            /// <summary>Removes only the marker still bound to this retained file.</summary>
            internal void Remove()
            {
                Verify();
                LocalEvidenceLifecycle.RetireControlFile(path, stream);
                Dispose();
            }

            /// <summary>Closes the retained handle without changing the named marker.</summary>
            public void Dispose() => stream.Dispose();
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
    /// <param name="readAvailableBytes">Optional disk reader for deterministic local admission tests.</param>
    internal static async Task<int> RunAsync(string repository, string operation, string gitDirectory,
        Func<string, ManagedRun, Task<RunOutcome>> run, string? explicitOutput = null, CancellationToken cancellationToken = default,
        Func<string, long>? readAvailableBytes = null)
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
            ? await RunExplicitOutputAsync(explicitOutput, pending, operation, run, readAvailableBytes)
            : await RunManagedOutputAsync(repository, operation, control, pending, run, cancellationToken, readAvailableBytes);
    }

    private static async Task<int> RunExplicitOutputAsync(string output, string pending, string operation,
        Func<string, ManagedRun, Task<RunOutcome>> run, Func<string, long>? readAvailableBytes)
    {
        using var state = new ManagedRun(null) { ReadAvailableBytes = readAvailableBytes };
        var outcome = await state.RunWithRetryGuardAsync(output, pending, operation, run);
        state.OutputClaim?.VerifyIdentity();
        if (outcome.Publication?.Manifest is { } manifest)
        {
            var summary = PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ProofDirectoryName,
                RepositoryEvidenceOutputLayout.SummaryFileName);
            await RepositoryEvidenceOutputMessages.AppendSummaryBestEffortAsync(summary,
                RepositoryEvidenceOutputMessages.CompletedSummaryNote(manifest), state.OutputClaim);
        }
        state.Settle();
        ReportGateSuccess(outcome);
        return 0;
    }

    private static async Task<int> RunManagedOutputAsync(string repository, string operation, string control, string pending,
        Func<string, ManagedRun, Task<RunOutcome>> run, CancellationToken cancellationToken, Func<string, long>? readAvailableBytes)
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
        using var state = new ManagedRun(packageCache, reuse)
        { RetainedBytes = retained, Workspace = workspace, ReadAvailableBytes = readAvailableBytes };
        var cleanup = false;
        var preserveResult = false;
        RunOutcome outcome;

        try
        {
            state.Journal = LocalEvidenceLifecycle.Start(control, workspace.RootPath, operation);
            RepositoryEvidenceOutputMessages.AnnounceBestEffort("Local evidence scratch: " + output);
            outcome = await state.RunWithRetryGuardAsync(output, pending, operation, run);
            state.Journal.Record("settled");
            if (outcome.Publication is { } publication)
            {
                var inputDigest = outcome.ReusableInputDigest;
                var archiveDigest = await publisher.PublishSuccessAsync(publication, inputDigest is not null, cancellationToken);
                preserveResult = true;
                state.Journal.Record("published", archiveDigest: archiveDigest);
                if (reuse is not null && inputDigest is not null && archiveDigest is not null)
                    reuse.RecordSuccess(inputDigest, archiveDigest);
            }
            cleanup = true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            preserveResult = true;
            cleanup = await RecordFailureAsync(state, publisher, output, exception);
            throw;
        }
        finally
        {
            using var journal = state.Journal;
            if (cleanup)
                await DisposeWorkspaceAsync(state, workspace, preserveResult);
            else
            {
                workspace.ReleaseOwnership();
                state.RecordPhase("retained");
                RepositoryEvidenceOutputMessages.ReportFileFailure(
                    "Local evidence scratch retained for inspection: " + workspace.RootPath);
            }
        }

        state.Settle();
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

    // A failed run may release its scratch only after preserving any diagnostics and confirming settlement.
    private static async Task<bool> RecordFailureAsync(ManagedRun state, LocalEvidenceArchive publisher,
        string output, Exception exception)
    {
        state.RecordPhase(exception is OperationCanceledException ? "cancelled" : "failed");
        try
        {
            // Admission refusals produce no execution evidence. Preserve the earlier failure ZIP.
            if (!state.Deferred && Directory.Exists(output))
            {
                publisher.PublishDiagnostic($"Failed: {exception.GetType().Name}: {exception.Message}",
                    finalized: state.Outcome?.Publication?.Manifest is not null,
                    cancelled: exception is OperationCanceledException);
                state.RecordPhase("diagnostics-published");
            }
            return !state.CleanupUnconfirmed && !state.RetainCandidate && await CanCleanFailedRunAsync(output);
        }
        catch (Exception archiveFailure) when (archiveFailure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            RepositoryEvidenceOutputMessages.ReportFileFailure(
                $"Could not retain the failed local evidence: {archiveFailure.Message}");
            return false;
        }
    }

    private static async Task DisposeWorkspaceAsync(ManagedRun state, EvidenceWorkspace workspace, bool preserveResult)
    {
        try
        {
            state.RecordPhase("disposing");
            await workspace.DisposeAsync();
            state.Journal?.MarkRemoved();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Keep an original failure or a published result. A failed deletion leaves scratch to inventory,
            // but does not imply that a previously settled producer is still running.
            workspace.ReleaseOwnership();
            state.RecordPhase("disposal-failed");
            if (!preserveResult) throw;
            RepositoryEvidenceOutputMessages.ReportFileFailure(
                $"Could not remove local evidence scratch at {workspace.RootPath}: {exception.Message}");
        }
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
