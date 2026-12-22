using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>One invocation of the distributed check. Omit the distribution to run the complete comparison locally.</summary>
/// <param name="Phase">Head capture, base capture or final verification.</param>
/// <param name="Shard">Compiler owner group for a capture. Verification always reads every group.</param>
/// <param name="Reports">Absolute directory for this comparison's reports, separate from the compiler snapshots.</param>
internal sealed record PathPolicyShard(string Phase, string? Shard, string Reports)
{
    /// <summary>Complete partition required at both revisions. The workflow matrices must match this list.</summary>
    internal static IReadOnlyList<string> Names { get; } = ["core", "auth", "aspire", "data", "web", "docs", "likec4", "tools", "cli", "evidence", "samples", "fixtures", "compatibility"];

    /// <summary>Rejects partial or unknown selections. Only the unqualified command and verify can pass the policy.</summary>
    internal static PathPolicyShard? Parse(string? phase, string? shard, string? reports)
    {
        if (phase is null && shard is null && reports is null)
            return null;
        if (phase is null || string.IsNullOrWhiteSpace(reports) || !(phase switch
        {
            "head" or "base" => shard is not null && Names.Contains(shard, StringComparer.Ordinal),
            "verify" => shard is null,
            _ => false,
        }))
            throw new ValidationUsageException($"Use --phase head|base --shard <{string.Join('|', Names)}> --reports <directory> or --phase verify --reports <directory>.");
        return new(phase, shard, Path.GetFullPath(reports));
    }

    /// <summary>Names a report using only validated phase and shard names, never repository input paths.</summary>
    internal string FileFor(string phase, string shard) => PathUtils.PathUnder(Reports, $"{phase}-{shard}.json");

    /// <summary>Assigns each repository-relative compiler entry, including new projects and scripts, to exactly one worker.</summary>
    /// <remarks>Keep nested outputs away from their enclosing globs and isolate the two source-built feeds.
    /// Assignment controls only scheduling. Every worker evaluates the entire graph before selecting owners.</remarks>
    internal static string ForOwner(string entry)
    {
        if (entry.StartsWith("tests/config-key-compatibility/", StringComparison.Ordinal))
            return "compatibility";
        if (entry.StartsWith("examples/appsurface-likec4-package-consumer/", StringComparison.Ordinal))
            return "tools";
        if (entry.Contains("/runtimes/", StringComparison.Ordinal) || entry.Contains("/realm-ready/", StringComparison.Ordinal)
            || entry.Contains("/content/durable-worker/", StringComparison.Ordinal)
            || entry.Contains("/ForgeTrust.AppSurface.Docs.LikeC4/Tasks/", StringComparison.Ordinal)
            || entry.Contains("/ForgeTrust.AppSurface.Evidence.Validation/fixtures/", StringComparison.Ordinal)
            || entry.Contains("/native/procedures/", StringComparison.Ordinal))
            return "fixtures";

        return entry.Split('/')[0] switch
        {
            "Auth" when entry.StartsWith("Auth/ForgeTrust.AppSurface.Auth.Aspire.", StringComparison.Ordinal) => "aspire",
            "Aspire" => "aspire",
            "Auth" => "auth",
            "Durable" or "Config" or "PostgreSql" or "Flow" => "data",
            "Web" when entry.StartsWith("Web/ForgeTrust.AppSurface.Docs.LikeC4/", StringComparison.Ordinal)
                || entry.StartsWith("Web/ForgeTrust.AppSurface.Docs.RepositoryHost/", StringComparison.Ordinal) => "likec4",
            "Web" when entry.StartsWith("Web/ForgeTrust.AppSurface.Docs", StringComparison.Ordinal) => "docs",
            "Web" => "web",
            "tools" => "tools",
            "Cli" => "cli",
            "Evidence" or "Coverage" => "evidence",
            "examples" => "samples",
            "tests" when entry.StartsWith("tests/keycloak-identity-feasibility/", StringComparison.Ordinal)
                && entry.Count(c => c == '/') > 2 => "fixtures",
            _ => "core",
        };
    }
}
