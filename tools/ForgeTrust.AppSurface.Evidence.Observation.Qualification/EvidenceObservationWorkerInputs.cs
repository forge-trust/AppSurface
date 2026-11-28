using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;

namespace ForgeTrust.AppSurface.Evidence.Observation.Qualification;

/// <summary>Re-resolves protected worker inputs without importing any subject policy, catalogue or verifier.</summary>
/// <remarks>The caller arms supervision before this operation and tracks the complete task under the admission deadline.</remarks>
internal static class EvidenceObservationWorkerInputs
{
    /// <summary>Reads counted protected policy bytes and binds the launcher's byte digest before planning.</summary>
    internal static async Task<EvidencePlan> ResolveAsync(
        EvidenceLinuxWorkerDescriptor descriptor, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(descriptor.PolicyFile, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var bytes = await ReadBoundFileAsync(input, descriptor.PolicySha256, cancellationToken).ConfigureAwait(false);
        var policy = EvidenceCanonicalJson.Deserialize<EvidencePolicy>(bytes);
        var planner = new EvidencePlanner();
        var paths = descriptor.Paths.Select(static path => new NormalizedDiffPath(path)).ToList();
        if (descriptor.DiffFile is not null)
        {
            // The launcher selects an immutable copied diff beneath protected tooling, not a subject-selected path.
            if (!descriptor.DiffFile.StartsWith(descriptor.ToolRoot.TrimEnd('/') + "/", StringComparison.Ordinal))
                throw new EvidenceAdmissionException("ASEVD403", "The diff source is not a protected snapshot.");
            await using var diff = new FileStream(descriptor.DiffFile, FileMode.Open, FileAccess.Read, FileShare.Read,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var diffBytes = await ReadBoundFileAsync(diff, descriptor.DiffSha256!, cancellationToken).ConfigureAwait(false);
            paths.AddRange(EvidenceUnifiedDiffReader.Read(System.Text.Encoding.UTF8.GetString(diffBytes)));
        }

        return planner.Resolve(policy, paths);
    }

    // Count and hash the actual read, including EOF; the initial length only caps allocation.
    private static async Task<byte[]> ReadBoundFileAsync(FileStream input, string digest,
        CancellationToken cancellationToken)
    {
        var length = input.Length;
        if (length is <= 0 or > EvidenceCanonicalJson.MaximumInputBytes)
            throw new EvidenceAdmissionException("ASEVD403", "Protected input exceeded its byte limit.");

        using var output = new MemoryStream((int)length);
        var result = await EvidenceArtifactStream.HashAsync(input, length, cancellationToken, output).ConfigureAwait(false);
        if (result.Status != EvidenceArtifactLengthStatus.Exact || result.Digest != digest)
            throw new EvidenceAdmissionException("ASEVD403", "Protected input bytes changed after launcher binding.");

        return output.ToArray();
    }
}
