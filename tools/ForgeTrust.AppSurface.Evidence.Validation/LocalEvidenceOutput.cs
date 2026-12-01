using System.IO.Compression;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Owns the default local validation scratch and publishes bounded-history results in the worktree.</summary>
internal static class LocalEvidenceOutput
{
    private const string ProofPrefix = RepositoryEvidenceOutputLayout.ProofDirectoryName + "/";
    private const string ProofManifestEntry = ProofPrefix + RepositoryEvidenceOutputLayout.ManifestFileName;
    private const string ProofSummaryEntry = ProofPrefix + RepositoryEvidenceOutputLayout.SummaryFileName;
    private const string PackageChecksDirectory = ProofPrefix + RepositoryEvidenceOutputLayout.PackageChecksDirectoryName;

    private static readonly HashSet<string> ExactArchivePaths = CreateExactArchivePaths();

    private static readonly ArchiveDirectory[] ArchiveDirectories =
    [
        new(RepositoryEvidenceOutputLayout.PlanDirectoryName, recursive: true),
        new(ProofPrefix + RepositoryEvidenceOutputLayout.ArtifactsDirectoryName, recursive: true),
        new(ProofPrefix + "coverage", recursive: true, ShouldRetainCoverageFile),
        new(PackageChecksDirectory + "/artifacts", recursive: false,
            static path => path.EndsWith(".md", StringComparison.Ordinal)),
    ];

    private static HashSet<string> CreateExactArchivePaths()
    {
        var paths = new HashSet<string>(StringComparer.Ordinal)
        {
            "changed-paths.json",
            "changed.patch",
            "local-policy.json",
            "source-state.json",
            "package-build.log",
            RepositoryEvidenceOutputLayout.SummaryFileName,
            ProofPrefix + RepositoryEvidenceOutputLayout.PlanFileName,
            ProofManifestEntry,
            ProofSummaryEntry,
            ProofPrefix + RepositoryEvidenceOutputLayout.SelectionFileName,
            $"{PackageChecksDirectory}/{RepositoryEvidenceOutputLayout.ArtifactsDirectoryName}/{RepositoryEvidenceOutputLayout.PackageArtifactManifestFileName}",
        };

        foreach (var stageName in RepositoryEvidenceOutputLayout.PackageCheckStageNames)
            paths.Add(RepositoryEvidenceOutputLayout.PackageCheckLogArchiveEntryName(stageName));

        return paths;
    }

    private static readonly EnumerationOptions OutputFiles = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MaxRecursionDepth = 64,
    };

    /// <summary>Tracks cleanup and the inputs to archive publication for one execution or plan.</summary>
    /// <param name="packageRestoreCache">The private restore cache, or null for explicit output.</param>
    internal sealed class ManagedRun(string? packageRestoreCache)
    {
        private bool _hostCleanupUnconfirmed;

        /// <summary>Gets the private package-gate restore cache when output is managed.</summary>
        internal string? PackageRestoreCache { get; } = packageRestoreCache;

        /// <summary>Gets the tracker for command cleanup, including nested source checks.</summary>
        internal RepositoryCommandSettlement Settlement { get; } = new();

        /// <summary>Gets whether started commands and the evidence host have confirmed cleanup.</summary>
        internal bool CleanupUnconfirmed => _hostCleanupUnconfirmed || Settlement.HasUnconfirmedCleanup;

        /// <summary>Records that host execution must report cleanup before publishing a result.</summary>
        internal void BeginHostExecution() => _hostCleanupUnconfirmed = true;

        /// <summary>Records whether the host confirmed cleanup.</summary>
        internal void RecordHostCleanup(bool completed) => _hostCleanupUnconfirmed = !completed;

        /// <summary>Leaves the retained archive in place when the local inventory is empty.</summary>
        internal bool SkipArchive { get; set; }

        /// <summary>Gets the expected identities of replay inputs and artifacts in the staged archive.</summary>
        internal IReadOnlyDictionary<string, ArchiveEntry>? ExpectedArchiveEntries { get; private set; }

        /// <summary>Gets the finalized execution manifest, if this invocation executed a plan.</summary>
        internal EvidenceManifest? FinalizedManifest { get; private set; }

        /// <summary>Records the expected archive entries for verification after staging.</summary>
        /// <param name="plan">The plan produced for this invocation.</param>
        /// <param name="replayInputs">The original policy and changed-path inventory.</param>
        /// <param name="manifest">The finalized manifest, or null when only planning.</param>
        internal void RecordPublicationInputs(EvidencePlan plan, IReadOnlyDictionary<string, ArchiveEntry> replayInputs,
            EvidenceManifest? manifest)
        {
            var entries = new Dictionary<string, ArchiveEntry>(replayInputs, StringComparer.Ordinal)
            {
                [RepositoryEvidenceOutputLayout.PlanDirectoryName + "/" + RepositoryEvidenceOutputLayout.PlanFileName] =
                    ArchiveEntry.Snapshot(EvidenceCanonicalJson.Serialize(plan)),
            };
            if (manifest is not null)
            {
                entries.Add(ProofManifestEntry,
                    ArchiveEntry.Snapshot(EvidenceCanonicalJson.Serialize(manifest)));
                foreach (var producer in manifest.ProducerResults)
                {
                    foreach (var artifact in producer.Artifacts ?? [])
                    {
                        var entry = $"{ProofPrefix}{RepositoryEvidenceOutputLayout.ArtifactsDirectoryName}/{producer.ProducerId}/{artifact.RelativePath}";
                        entries.Add(entry, new(artifact.LengthBytes, artifact.Sha256));
                    }
                }
            }
            ExpectedArchiveEntries = entries;
            FinalizedManifest = manifest;
        }
    }

    /// <summary>The expected bytes for a replay entry written to a compact archive.</summary>
    /// <param name="Length">The original byte length.</param>
    /// <param name="Sha256">The original SHA-256 digest.</param>
    internal sealed record ArchiveEntry(long Length, string Sha256)
    {
        /// <summary>Records the identity of a replay input before execution can change it.</summary>
        internal static ArchiveEntry Snapshot(ReadOnlySpan<byte> bytes) => new(bytes.Length, EvidenceDigest.Sha256(bytes));
    }

    /// <summary>Runs against fresh scratch and replaces the matching compact archive after the run.</summary>
    /// <remarks>Planning and execution share the worktree lock in both output modes. A pending cleanup marker blocks only execution.</remarks>
    /// <param name="repository">The worktree that owns the managed output.</param>
    /// <param name="operation">The local execution or planning operation.</param>
    /// <param name="gitDirectory">The worktree-specific Git metadata directory.</param>
    /// <param name="run">Receives fresh scratch and the managed run's services.</param>
    /// <param name="explicitOutput">The caller's fresh unpacked output directory, if supplied.</param>
    /// <param name="cancellationToken">Cancels managed success publication before the verified archive replaces its predecessor.</param>
    internal static async Task<int> RunAsync(string repository, string operation, string gitDirectory,
        Func<string, ManagedRun, Task<int>> run, string? explicitOutput = null, CancellationToken cancellationToken = default)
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
            Console.Error.WriteLine(message);
            throw new InvalidOperationException(message);
        }

        if (explicitOutput is not null)
        {
            var explicitRun = new ManagedRun(null);
            var explicitExitCode = await RunWithRetryGuardAsync(explicitOutput, explicitRun, pending, run);
            if (explicitExitCode == 0 && explicitRun.FinalizedManifest is { } manifest)
            {
                var summary = PathUtils.PathUnder(explicitOutput, RepositoryEvidenceOutputLayout.ProofDirectoryName,
                    RepositoryEvidenceOutputLayout.SummaryFileName);
                await RepositoryEvidenceOutputMessages.AppendSummaryBestEffortAsync(summary,
                    RepositoryEvidenceOutputMessages.CompletedSummaryNote(manifest));
            }
            ReportGateSuccess(explicitRun, explicitExitCode);
            return explicitExitCode;
        }

        var results = RequireDirectory(PathUtils.PathUnder(repository, "TestResults"));
        var evidence = RequireDirectory(PathUtils.PathUnder(results, "repository-evidence"));
        var root = RequireDirectory(PathUtils.PathUnder(evidence, "local"));

        // Package discovery skips hidden directories. Generated consumer projects belong in scratch.
        var scratch = RequireDirectory(PathUtils.PathUnder(root, ".scratch"));
        var packageCache = PathUtils.PathUnder(scratch, "package-restore");
        RequirePlainPath(packageCache);
        var workspace = EvidenceWorkspace.Create(scratch, new(MinimumFreeBytes: 0));
        var output = workspace.GetPath("run");
        var archivePrefix = operation == "local-plan" ? "latest-plan" : "latest";
        var state = new ManagedRun(packageCache);
        var cleanup = false;
        var runFailed = false;
        int exitCode;
        Console.WriteLine("Local evidence scratch: " + output);
        try
        {
            try
            {
                exitCode = await RunWithRetryGuardAsync(output, state, pending, run);
                if (!state.SkipArchive)
                {
                    if (exitCode == 0)
                        PublishSuccessArchive();
                    else
                        PublishDiagnosticArchive($"Exit code: {exitCode}");
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                runFailed = true;
                try
                {
                    if (Directory.Exists(output))
                    {
                        PublishDiagnosticArchive($"Failed: {exception.GetType().Name}: {exception.Message}",
                            cancelled: exception is OperationCanceledException);
                    }
                    cleanup = !state.CleanupUnconfirmed && await CanCleanFailedRunAsync(output);
                }
                catch (Exception archiveFailure) when (archiveFailure is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    Console.Error.WriteLine($"Could not retain the failed local evidence: {archiveFailure.Message}");
                }

                throw;
            }

            cleanup = !state.CleanupUnconfirmed && (exitCode == 0 || await CanCleanFailedRunAsync(output));
        }
        finally
        {
            if (!cleanup)
            {
                Console.Error.WriteLine("Local evidence scratch retained for inspection: " + workspace.RootPath);
            }
            else
            {
                try
                {
                    await workspace.DisposeAsync();
                }
                catch (Exception exception) when (runFailed && exception is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not remove local evidence scratch at {workspace.RootPath}: {exception.Message}");
                }
            }
        }

        ReportGateSuccess(state, exitCode);
        return exitCode;

        void PublishSuccessArchive()
        {
            var name = archivePrefix + ".zip";
            var staged = workspace.GetPath(name + ".staging");
            var expectedEntries = state.ExpectedArchiveEntries;
            var summaryNote = state.FinalizedManifest is { } manifest
                ? RepositoryEvidenceOutputMessages.CompletedSummaryNote(manifest)
                : null;
            WriteArchive(staged, output, "Exit code: 0", expectedEntries: expectedEntries, summaryNote: summaryNote);
            if (expectedEntries is not null)
                VerifyArchive(staged, expectedEntries);

            var destination = GetArchiveDestination(name);
            cancellationToken.ThrowIfCancellationRequested();
            ReplaceArchive(staged, destination);
        }

        void PublishDiagnosticArchive(string status, bool cancelled = false)
        {
            var name = archivePrefix + (cancelled ? "-cancelled.zip" : "-failure.zip");
            var staged = workspace.GetPath(name + ".staging");
            var finalized = state.FinalizedManifest is not null;
            var outcome = cancelled ? "was cancelled" : "failed";
            WriteArchive(staged, output, status, omittedEntry: finalized ? ProofManifestEntry : null,
                summaryNote: finalized ? $"\nArchive publication {outcome} after manifest finalization. See `run-status.txt` for details.\n" : null);
            ReplaceArchive(staged, GetArchiveDestination(name));
        }

        string GetArchiveDestination(string name)
        {
            var destination = PathUtils.PathUnder(root, name);
            RequirePlainPath(destination);
            return destination;
        }
    }

    private static void ReportGateSuccess(ManagedRun state, int exitCode)
    {
        if (exitCode == 0 && state.FinalizedManifest is { } manifest)
            Console.WriteLine($"Local evidence gate passed: {manifest.ClaimKind}. This run covers the current OS; CI requires its native matrix.");
    }

    private static async Task<int> RunWithRetryGuardAsync(string output, ManagedRun state, string pending,
        Func<string, ManagedRun, Task<int>> run)
    {
        // Planning may proceed while an earlier invocation owns the marker. Only its creator can clear it.
        var ownsMarker = !Path.Exists(pending);
        if (ownsMarker)
        {
            using var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream);
            writer.WriteLine(output);
        }

        int exitCode;
        try
        {
            exitCode = await run(output, state);
            if (exitCode == 0 && state.CleanupUnconfirmed)
                throw new InvalidOperationException("Local evidence cleanup could not be confirmed.");
        }
        catch (Exception failure) when (failure is not OutOfMemoryException and not StackOverflowException)
        {
            state.Settlement.Observe(failure);
            if (ownsMarker && !state.CleanupUnconfirmed)
            {
                try { File.Delete(pending); }
                catch (Exception markerFailure) when (markerFailure is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not clear the local evidence cleanup marker at {pending}: {markerFailure.Message}");
                }
            }
            throw;
        }

        if (ownsMarker && !state.CleanupUnconfirmed)
            File.Delete(pending);
        return exitCode;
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

    private static void WriteArchive(string staged, string output, string status,
        IReadOnlyDictionary<string, ArchiveEntry>? expectedEntries = null, string? omittedEntry = null,
        string? summaryNote = null)
    {
        using var archive = ZipFile.Open(staged, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(archive.CreateEntry("run-status.txt").Open()))
            writer.WriteLine(status);

        if (!Directory.Exists(output))
            return;

        var files = new FileSystemEnumerable<string>(output, static (ref FileSystemEntry entry) => entry.ToFullPath(), OutputFiles)
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                CanTraverseArchiveDirectory(RelativeArchivePath(output, entry.ToFullPath()), expectedEntries),
        };
        string? originalSummary = null;
        foreach (var file in files)
        {
            var relative = RelativeArchivePath(output, file);
            if (summaryNote is not null && relative == ProofSummaryEntry)
                originalSummary = file;
            else if (relative != omittedEntry && (expectedEntries?.ContainsKey(relative) == true || ShouldRetain(relative)))
                archive.CreateEntryFromFile(file, relative, CompressionLevel.Fastest);
        }

        if (summaryNote is not null)
        {
            using var summary = archive.CreateEntry(ProofSummaryEntry, CompressionLevel.Fastest).Open();
            if (originalSummary is not null)
            {
                using var original = File.OpenRead(originalSummary);
                original.CopyTo(summary);
            }
            summary.Write(Encoding.UTF8.GetBytes(summaryNote));
        }
    }

    private static void ReplaceArchive(string staged, string destination)
    {
        File.Move(staged, destination, overwrite: true);
        Console.WriteLine("Local evidence output: " + destination);
    }

    private static void VerifyArchive(string path, IReadOnlyDictionary<string, ArchiveEntry> expectedEntries)
    {
        using var archive = ZipFile.OpenRead(path);
        foreach (var (name, proof) in expectedEntries)
        {
            var entry = archive.GetEntry(name);
            if (entry is null || entry.Length != proof.Length)
                throw new InvalidDataException("Local evidence archive is missing the verified bytes for " + name);
            using var content = entry.Open();
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(content)), proof.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Local evidence archive digest mismatch for " + name);
        }
    }

    /// <summary>Identifies directories that may contain entries eligible for the compact archive.</summary>
    /// <param name="path">The directory path relative to scratch, with forward slash separators.</param>
    /// <returns>Whether archive enumeration should enter the directory.</returns>
    /// <param name="expectedEntries">Expected archive entries whose directories must also be traversed.</param>
    internal static bool CanTraverseArchiveDirectory(string path, IReadOnlyDictionary<string, ArchiveEntry>? expectedEntries = null)
    {
        var prefix = path + "/";
        return ExactArchivePaths.Any(file => file.StartsWith(prefix, StringComparison.Ordinal))
            || ArchiveDirectories.Any(directory => directory.CanTraverse(prefix))
            || expectedEntries?.Keys.Any(file => file.StartsWith(prefix, StringComparison.Ordinal)) == true;
    }

    private static string RelativeArchivePath(string output, string path) =>
        Path.GetRelativePath(output, path).Replace(Path.DirectorySeparatorChar, '/');

    private static bool ShouldRetain(string path)
    {
        if (ExactArchivePaths.Contains(path))
            return true;
        foreach (var directory in ArchiveDirectories)
        {
            if (directory.ShouldRetain(path))
                return true;
        }

        return false;
    }

    private static bool ShouldRetainCoverageFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("junit-", StringComparison.Ordinal)
            || name is "coverage.cobertura.xml" or "timings.json" or "summary.txt" or "reportgenerator-summary.txt"
                or "slow-test-diagnostics.json" or "slow-test-diagnostics.md" or "coverage-gate.json" or "coverage-gate.md"
                or "coverage-patch-targets.json" or "coverage-patch-targets.md";
    }

    private sealed class ArchiveDirectory(string path, bool recursive, Func<string, bool>? retainFile = null)
    {
        private readonly string _prefix = path + "/";

        public bool CanTraverse(string directoryPrefix) =>
            _prefix.StartsWith(directoryPrefix, StringComparison.Ordinal)
            || (recursive && directoryPrefix.StartsWith(_prefix, StringComparison.Ordinal));

        public bool ShouldRetain(string file) =>
            file.StartsWith(_prefix, StringComparison.Ordinal)
            && (recursive || !file.AsSpan(_prefix.Length).Contains('/'))
            && (retainFile?.Invoke(file) ?? true);
    }

    private static FileStream Acquire(string path)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            Console.Error.WriteLine("Could not lock local evidence output. Wait for the other local validation in this worktree to finish.");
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

    private static void RequirePlainPath(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Local evidence storage cannot use symbolic links or reparse points: " + path);
        }
        catch (FileNotFoundException)
        {
            // A destination is allowed to be absent before it is created.
        }
    }
}
