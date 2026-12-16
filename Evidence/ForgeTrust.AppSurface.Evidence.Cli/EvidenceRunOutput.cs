using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>Owns the shared run output names and the retirement of artifacts from an earlier run.</summary>
internal static class EvidenceRunOutput
{
    /// <summary>The canonical plan file shared by planning, execution, and adjacent-plan verification.</summary>
    internal const string PlanFileName = "evidence-plan.json";

    /// <summary>The canonical manifest file in a run output directory.</summary>
    internal const string ManifestFileName = "evidence-manifest.json";

    /// <summary>The human-readable summary file shared by planning and execution.</summary>
    internal const string SummaryFileName = "evidence-summary.json";

    /// <summary>Formats the artifact paths for the CLI in the supplied display order.</summary>
    /// <param name="outputDirectory">The directory receiving the artifacts.</param>
    /// <param name="fileNames">Artifact filenames under that directory, in display order.</param>
    /// <returns>Comma-separated paths. Relative output directories are shown relative to the current directory.</returns>
    internal static string FormatArtifactPaths(string outputDirectory, params string[] fileNames)
    {
        var currentDirectory = Directory.GetCurrentDirectory();
        var showRelative = !Path.IsPathFullyQualified(outputDirectory);
        return string.Join(", ", fileNames.Select(fileName =>
        {
            var path = PathUtils.PathUnder(outputDirectory, fileName);
            return showRelative ? Path.GetRelativePath(currentDirectory, path) : path;
        }));
    }

    /// <summary>
    /// Deletes the manifest, the summary and the selected <c>test</c> and scoped coverage producers' artifact directories of an earlier run.
    /// </summary>
    /// <param name="outputDirectory">The evidence output directory.</param>
    /// <param name="plan">The validated plan about to run.</param>
    /// <remarks>
    /// <para>Call after validating and bounding the new plan, before publishing it or starting producers.</para>
    /// <para>
    /// Retiring the manifest prevents a cancelled rerun from leaving an earlier passing manifest bound to an identical
    /// plan. Until a replacement manifest is written, <c>verify</c> reports a missing manifest.
    /// </para>
    /// <para>
    /// The CLI owns per-producer artifact directories for <c>test</c> and scoped coverage. The planner requires their
    /// ids to be a single safe path segment (<c>ASEVD149</c>, <c>ASEVD151</c>), and retirement constructs paths only
    /// for those producers.
    /// </para>
    /// </remarks>
    /// <exception cref="EvidenceCliException">
    /// <c>ASEVD216</c>: the <c>artifacts</c> directory or a producer directory to retire is a symbolic link or other
    /// reparse point, so deleting through it could remove files outside the output directory. Nothing is deleted
    /// when this is thrown.
    /// </exception>
    internal static void RetirePrevious(string outputDirectory, EvidencePlan plan)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentNullException.ThrowIfNull(plan);
        if (!Directory.Exists(outputDirectory))
        {
            return;
        }

        // Every link check runs before anything is deleted, so a rejected run leaves the earlier outputs as they were.
        var artifactRoot = PathUtils.PathUnder(outputDirectory, "artifacts");
        string[] retired = [];
        if (Directory.Exists(artifactRoot))
        {
            RejectLinkedDirectory(artifactRoot);
            retired = plan.Profile.Producers
                .Where(static producer => TestEvidenceRunSupport.IsTestProducer(producer) || CoverageEvidenceProducer.IsScopedProducer(producer))
                .Select(producer => PathUtils.PathUnder(artifactRoot, producer.Id))
                .Where(Directory.Exists)
                .ToArray();
            foreach (var directory in retired)
            {
                RejectLinkedDirectory(directory);
            }
        }

        File.Delete(PathUtils.PathUnder(outputDirectory, ManifestFileName));
        File.Delete(PathUtils.PathUnder(outputDirectory, SummaryFileName));
        foreach (var directory in retired)
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void RejectLinkedDirectory(string directory)
    {
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new EvidenceCliException(
                "ASEVD216",
                $"Evidence artifact directory '{directory}' is a symbolic link or other reparse point.",
                "Replace it with an ordinary directory inside the evidence output directory, or choose another --output; run never deletes through a link.");
        }
    }
}
