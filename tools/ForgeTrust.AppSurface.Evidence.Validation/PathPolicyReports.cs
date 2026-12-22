using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ForgeTrust.AppSurface.Evidence.Validation;

internal static partial class PathPolicyVerifier
{
    // Keep empty findings: even a clean file proves ownership and suppresses nearest-project fallback.
    private sealed record SourceScan(string Path, PathPolicyOwner Owner, bool Expanded, bool Fallback,
        PathPolicyLateBinding? LateBinding, List<Occurrence> Findings);
    private sealed record ConfigurationScan(string Configuration, List<SourceScan> Sources);
    private sealed record ScanReport(string Input, string Phase, string Shard, ConfigurationScan[] Scans, string Checksum);

    // Occurrence identities include ValueTuples. Omitting fields would silently discard their pairing keys.
    /// <summary>Preserves tuple keys and rejects incomplete or unexpected report fields on both transport paths.</summary>
    internal static readonly JsonSerializerOptions ReportOptions = new()
    {
        IncludeFields = true,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    /// <summary>Binds a report to both commits and the exact source, expansion and fallback sets selected for this phase.</summary>
    private static string ReportInput(RepositoryChangeSet range, PathPolicyScanSnapshot snapshot) =>
        Digest(new
        {
            Version = 2,
            range.HeadCommit,
            range.BaseCommit,
            range.SourceDigest,
            snapshot.Label,
            Sources = snapshot.Paths.Order(StringComparer.Ordinal),
            Required = snapshot.RequiredPaths.Order(StringComparer.Ordinal),
            Owners = snapshot.ExpandOwners.Order(StringComparer.Ordinal),
            Late = snapshot.LateSourceCandidates?.Order(StringComparer.Ordinal),
        });

    private static string Digest<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, ReportOptions)));

    /// <summary>Publishes the assigned configuration scans exactly once. Collection alone never makes a policy decision.</summary>
    private static async Task WriteReportAsync(PathPolicyDistribution.Capture capture, RepositoryChangeSet range,
        PathPolicyScanSnapshot snapshot, ConfigurationScan[] scans, CancellationToken cancellationToken)
    {
        var input = ReportInput(range, snapshot);
        var shard = capture.Worker.Name;
        var report = new ScanReport(input, snapshot.Label, shard, scans, Digest((input, shard, scans)));
        Directory.CreateDirectory(capture.Reports);
        var path = capture.FileFor(report.Phase, capture.Worker);
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, report, ReportOptions, cancellationToken);
    }

    /// <summary>Reassembles a single revision only from all expected partitions in the current comparison.</summary>
    /// <remarks>The workflow supplies same-attempt artifacts. The checksum detects transport corruption, not publisher identity.</remarks>
    private static async Task<ConfigurationScan[]> ReadReportsAsync(PathPolicyDistribution.Verify verification, RepositoryChangeSet range,
        PathPolicyScanSnapshot snapshot, CancellationToken cancellationToken)
    {
        var input = ReportInput(range, snapshot);
        var scans = new List<ConfigurationScan>();
        var covered = new HashSet<(string Path, PathPolicyOwner Owner)>();
        foreach (var worker in PathPolicyShard.All)
        {
            var path = verification.FileFor(snapshot.Label, worker);
            var file = new FileInfo(path);
            if (!file.Exists || file.LinkTarget is not null || file.Length > 64 * 1024 * 1024)
                throw new InvalidDataException($"Missing or invalid path policy report '{file.Name}'.");
            await using var stream = file.OpenRead();
            var report = await JsonSerializer.DeserializeAsync<ScanReport>(stream, ReportOptions, cancellationToken);
            if (report is null || report.Input != input || report.Phase != snapshot.Label || report.Shard != worker.Name
                || !report.Scans.Select(scan => scan?.Configuration).SequenceEqual(worker.Configurations)
                || report.Checksum != Digest((input, worker.Name, report.Scans)))
                throw new InvalidDataException($"Path policy report '{file.Name}' does not match this comparison.");

            foreach (var scan in report.Scans)
            {
                foreach (var source in scan.Sources)
                {
                    if (source is null || source.Owner.Configuration != scan.Configuration
                        || source.LateBinding is not null && (snapshot.Label != "base" || source.Fallback || source.LateBinding.Triggers.Length == 0)
                        || PathPolicyShard.ForOwner(source.Owner.EntryPath) != worker.Group || !covered.Add((source.Path, source.Owner))
                        || source.Findings.Any(finding => finding is null || finding.Path != source.Path || finding.Owner != source.Owner))
                        throw new InvalidDataException($"Invalid or duplicate compiler context in '{file.Name}'.");
                }
                scans.Add(scan);
            }
        }
        return scans.ToArray();
    }
}
