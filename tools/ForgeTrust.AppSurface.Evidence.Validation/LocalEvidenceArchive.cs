using System.IO.Compression;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.RepositoryTooling;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Stages, verifies, and publishes compact local evidence archives.</summary>
/// <param name="workspace">Owned workspace on the same volume as the retained archives.</param>
/// <param name="output">The current run's unpacked evidence directory.</param>
/// <param name="archiveDirectory">The worktree directory containing retained archives.</param>
/// <param name="archivePrefix">The archive name prefix for planning or execution.</param>
internal sealed class LocalEvidenceArchive(EvidenceWorkspace workspace, string output, string archiveDirectory, string archivePrefix)
{
    internal const string ExecutionArchivePrefix = "latest";
    internal const string PlanArchivePrefix = "latest-plan";

    private const string ProofPrefix = RepositoryEvidenceOutputLayout.ProofDirectoryName + "/";
    private const string ProofManifestEntry = ProofPrefix + RepositoryEvidenceOutputLayout.ManifestFileName;
    private const string ProofSummaryEntry = ProofPrefix + RepositoryEvidenceOutputLayout.SummaryFileName;
    private const string PackageChecksArtifactsDirectory = ProofPrefix + RepositoryEvidenceOutputLayout.PackageChecksDirectoryName
        + "/" + RepositoryEvidenceOutputLayout.ArtifactsDirectoryName;

    private static readonly HashSet<string> ExactArchivePaths = CreateExactArchivePaths();

    /// <summary>The six retained managed archive filenames published by local execution and planning.</summary>
    internal static IReadOnlyList<string> RetainedArchiveFileNames { get; } = Array.AsReadOnly(new[]
    {
        ArchiveFileName(ExecutionArchivePrefix),
        ArchiveFileName(ExecutionArchivePrefix, "failure"),
        ArchiveFileName(ExecutionArchivePrefix, "cancelled"),
        ArchiveFileName(PlanArchivePrefix),
        ArchiveFileName(PlanArchivePrefix, "failure"),
        ArchiveFileName(PlanArchivePrefix, "cancelled"),
    });

    private static string ArchiveFileName(string prefix, string? outcome = null) =>
        prefix + (outcome is null ? string.Empty : "-" + outcome) + ".zip";

    /// <summary>Gets the destination shared by publication, receipt verification, and output reporting.</summary>
    internal string SuccessfulArchivePath => PathUtils.PathUnder(archiveDirectory, ArchiveFileName(archivePrefix));

    private static readonly ArchiveDirectory[] ArchiveDirectories =
    [
        new(RepositoryEvidenceOutputLayout.PlanDirectoryName, int.MaxValue),
        new(ProofPrefix + RepositoryEvidenceOutputLayout.ArtifactsDirectoryName, int.MaxValue),
        new(ProofPrefix + "coverage", int.MaxValue, ShouldRetainCoverageFile),
        // Each scoped producer directory holds its command logs directly; its nested run/ tree is never entered.
        new(ProofPrefix + ScopedCoverageProducer.OutputDirectoryName, maximumDepth: 1,
            static path => path.EndsWith(".log", StringComparison.Ordinal)),
        new(PackageChecksArtifactsDirectory, maximumDepth: 0,
            static path => path.EndsWith(".md", StringComparison.Ordinal)),
    ];

    private static HashSet<string> CreateExactArchivePaths()
    {
        var paths = new HashSet<string>(StringComparer.Ordinal)
        {
            RepositoryEvidenceOutputLayout.ChangedPathsFileName,
            "changed.patch",
            RepositoryEvidenceOutputLayout.LocalPolicyFileName,
            RepositoryEvidenceOutputLayout.SourceStateFileName,
            "package-build.log",
            RepositoryEvidenceOutputLayout.SummaryFileName,
            ProofPrefix + RepositoryEvidenceOutputLayout.PlanFileName,
            ProofManifestEntry,
            ProofSummaryEntry,
            ProofPrefix + RepositoryEvidenceOutputLayout.SelectionFileName,
            $"{PackageChecksArtifactsDirectory}/{RepositoryEvidenceOutputLayout.PackageArtifactManifestFileName}",
            $"{PackageChecksArtifactsDirectory}/{PackageEvidenceFileNames.DurableTemplateConsumerReceipt}",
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

    /// <summary>The original replay input identities captured before starting evidence execution.</summary>
    /// <param name="ChangedPaths">The identity of the canonical changed-path inventory.</param>
    /// <param name="SourceState">The identity of the source record with HEAD, base, and source digest.</param>
    /// <param name="Policy">The identity of the derived local policy snapshot.</param>
    internal sealed record ReplayInputs(ArchiveEntry ChangedPaths, ArchiveEntry SourceState, ArchiveEntry Policy);

    /// <summary>The captured publication inputs used to verify a staged archive before replacement.</summary>
    /// <param name="ExpectedEntries">Canonical identities for the staged replay files and declared artifacts.</param>
    /// <param name="Manifest">The finalized manifest for an execution, or null for a plan.</param>
    internal sealed record Publication(IReadOnlyDictionary<string, ArchiveEntry> ExpectedEntries, EvidenceManifest? Manifest)
    {
        /// <summary>Captures replay and proof digests independently of the files read during archive staging.</summary>
        /// <param name="plan">The canonical plan produced for this invocation.</param>
        /// <param name="replayInputs">The original policy, changed-path inventory, and source record identities.</param>
        /// <param name="manifest">The finalized manifest, or null for planning.</param>
        internal static Publication Capture(EvidencePlan plan, ReplayInputs replayInputs,
            EvidenceManifest? manifest)
        {
            var entries = new Dictionary<string, ArchiveEntry>(StringComparer.Ordinal)
            {
                [RepositoryEvidenceOutputLayout.ChangedPathsFileName] = replayInputs.ChangedPaths,
                [RepositoryEvidenceOutputLayout.SourceStateFileName] = replayInputs.SourceState,
                [RepositoryEvidenceOutputLayout.LocalPolicyFileName] = replayInputs.Policy,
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
            return new(entries, manifest);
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

    /// <summary>Writes and verifies the staged ZIP before committing it as the latest successful archive.</summary>
    /// <param name="publication">The replay and proof bytes the archive must contain.</param>
    /// <param name="captureDigest">Whether to hash the verified ZIP bytes for a worktree reuse receipt.</param>
    /// <param name="cancellationToken">Cancels publication before the staged ZIP replaces the previous archive.</param>
    /// <returns>The verified ZIP digest when requested.</returns>
    internal async Task<string?> PublishSuccessAsync(Publication publication, bool captureDigest, CancellationToken cancellationToken)
    {
        var destination = SuccessfulArchivePath;
        var staged = workspace.GetPath(Path.GetFileName(destination) + ".staging");
        var summaryNote = publication.Manifest is { } manifest
            ? RepositoryEvidenceOutputMessages.CompletedSummaryNote(manifest)
            : null;
        WriteArchive(staged, "Exit code: 0", expectedEntries: publication.ExpectedEntries, summaryNote: summaryNote);
        VerifyArchive(staged, publication.ExpectedEntries);
        var archiveDigest = captureDigest ? await ValidationProof.HashAsync(staged, cancellationToken) : null;

        RepositoryEvidenceOutputLayout.RequirePlainPath(destination);
        cancellationToken.ThrowIfCancellationRequested();
        ReplaceArchive(staged, destination);
        return archiveDigest;
    }

    /// <summary>Publishes failure or cancellation diagnostics while preserving the prior successful archive.</summary>
    /// <param name="status">The failure message saved in the archive.</param>
    /// <param name="finalized">Whether to omit the finalized manifest and explain its omission in the summary.</param>
    /// <param name="cancelled">Whether the run stopped through cancellation.</param>
    internal void PublishDiagnostic(string status, bool finalized, bool cancelled)
    {
        var name = ArchiveFileName(archivePrefix, cancelled ? "cancelled" : "failure");
        var staged = workspace.GetPath(name + ".staging");
        var outcome = cancelled ? "was cancelled" : "failed";
        WriteArchive(staged, status, omittedEntry: finalized ? ProofManifestEntry : null,
            summaryNote: finalized ? $"\nArchive publication {outcome} after manifest finalization. See `run-status.txt` for details.\n" : null);
        ReplaceArchive(staged, GetArchiveDestination(name));
    }

    private string GetArchiveDestination(string name)
    {
        var destination = PathUtils.PathUnder(archiveDirectory, name);
        RepositoryEvidenceOutputLayout.RequirePlainPath(destination);
        return destination;
    }

    private void WriteArchive(string staged, string status,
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
        RepositoryEvidenceOutputMessages.AnnounceBestEffort("Local evidence output: " + destination);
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

    /// <param name="path">Directory relative to the run.</param>
    /// <param name="maximumDepth">How many levels of child directories to enter; zero keeps only direct files.</param>
    /// <param name="retainFile">Optional filter over the run-relative file path.</param>
    private sealed class ArchiveDirectory(string path, int maximumDepth, Func<string, bool>? retainFile = null)
    {
        private readonly string _prefix = path + "/";

        public bool CanTraverse(string directoryPrefix) =>
            _prefix.StartsWith(directoryPrefix, StringComparison.Ordinal)
            || IsWithinDepth(directoryPrefix);

        public bool ShouldRetain(string file) =>
            IsWithinDepth(file) && (retainFile?.Invoke(file) ?? true);

        private bool IsWithinDepth(string path) =>
            path.StartsWith(_prefix, StringComparison.Ordinal) && path.AsSpan(_prefix.Length).Count('/') <= maximumDepth;
    }
}
