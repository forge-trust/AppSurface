using System.Text;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>One phase of the distributed check. Omit it for a complete local comparison.</summary>
/// <param name="Reports">Absolute run directory shared by all phases, separate from compiler snapshots.</param>
internal abstract record PathPolicyDistribution(string Reports)
{
    /// <summary>Selects ordinary or distributed execution using the committed source expansion.</summary>
    internal sealed record Plan(string Reports) : PathPolicyDistribution(Reports)
    {
        /// <summary>Publishes the selected route once. An existing plan must never be overwritten.</summary>
        internal async Task WriteRouteAsync(bool broad, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(Reports);
            await using var output = new FileStream(PathUtils.PathUnder(Reports, "route"), FileMode.CreateNew, FileAccess.Write);
            await output.WriteAsync(Encoding.UTF8.GetBytes(broad ? "distributed" : "ordinary"), cancellationToken);
        }
    }

    /// <summary>Produces one worker report. Only capture phases have a worker assignment.</summary>
    /// <param name="Phase">Either <c>head</c> or <c>base</c>, matching the snapshot label.</param>
    /// <param name="Worker">Owner group and configuration to capture.</param>
    /// <param name="Reports">Run directory for the comparison.</param>
    internal sealed record Capture(string Phase, PathPolicyShard Worker, string Reports) : PathPolicyDistribution(Reports);

    /// <summary>Requires both complete report sets before issuing a distributed verdict.</summary>
    internal sealed record Verify(string Reports) : PathPolicyDistribution(Reports);

    /// <summary>Rejects incomplete phase selections and unknown, mis-cased or misplaced worker names.</summary>
    internal static PathPolicyDistribution? Parse(string? phase, string? shard, string? reports)
    {
        if (phase is null && shard is null && reports is null)
            return null;

        if (!string.IsNullOrWhiteSpace(reports))
        {
            switch (phase)
            {
                case "plan" when shard is null:
                    return new Plan(Path.GetFullPath(reports));
                case "verify" when shard is null:
                    return new Verify(Path.GetFullPath(reports));
                case "head" or "base" when PathPolicyShard.All.SingleOrDefault(worker => worker.Name == shard) is { } worker:
                    return new Capture(phase, worker, Path.GetFullPath(reports));
            }
        }

        throw new ValidationUsageException($"Use --phase head|base --shard <{string.Join('|', PathPolicyShard.Names)}> --reports <directory> or --phase plan|verify --reports <directory>.");
    }

    /// <summary>Names a report using only validated phase and worker names, never repository input paths.</summary>
    internal string FileFor(string phase, PathPolicyShard worker) => PathUtils.PathUnder(Reports, $"{phase}-{worker.Name}.json");
}

/// <summary>A compiler owner group assigned to one runner for one configuration.</summary>
/// <param name="Group">Owner group returned by <see cref="ForOwner"/>.</param>
/// <param name="Configuration">Single configuration to capture.</param>
internal sealed record PathPolicyShard(string Group, string Configuration)
{
    /// <summary>Two project groups in each isolated configuration, with the same assignments on both revisions.</summary>
    internal static IReadOnlyList<PathPolicyShard> All { get; } =
        [.. Split("projects"), .. Split("consumers")];

    /// <summary>Exact command-line identifiers in matrix order.</summary>
    internal static IEnumerable<string> Names => All.Select(worker => worker.Name);

    /// <summary>Worker identifier used on the command line and in report filenames.</summary>
    internal string Name => $"{Group}-{Configuration}";

    /// <summary>Configurations required in the report, in capture order.</summary>
    internal IReadOnlyList<string> Configurations => [Configuration];

    private static IEnumerable<PathPolicyShard> Split(string group) =>
        PathPolicyVerifier.Configurations.Select(configuration => new PathPolicyShard(group, configuration));

    /// <summary>Schedules web builds, examples and isolated consumer fixtures alongside the main project graph.</summary>
    /// <remarks>Only scheduling depends on the directory. Unrecognized entries always join the main group.
    /// Both groups evaluate the complete graph before selecting owners.</remarks>
    internal static string ForOwner(string entry) =>
        entry.StartsWith("Web/", StringComparison.Ordinal)
        || entry.StartsWith("examples/", StringComparison.Ordinal)
        || entry.StartsWith("tests/config-key-compatibility/", StringComparison.Ordinal)
        || entry.Contains("/content/durable-worker/", StringComparison.Ordinal)
        || entry.Contains("/ForgeTrust.AppSurface.Evidence.Validation/fixtures/", StringComparison.Ordinal)
        || entry.Contains("/realm-ready/", StringComparison.Ordinal)
        || entry.Contains("/native/procedures/", StringComparison.Ordinal)
        || entry.StartsWith("tests/keycloak-identity-feasibility/", StringComparison.Ordinal) && entry.Count(c => c == '/') > 2
            ? "consumers" : "projects";
}
