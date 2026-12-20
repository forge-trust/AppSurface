namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Defines the collector's canonical per-project Cobertura report layout.</summary>
internal static class CoverageProjectShard
{
    /// <summary>The directory containing the project shards under the collection root.</summary>
    internal const string DirectoryName = "projects";

    /// <summary>The filename used for each shard and the merged Cobertura report.</summary>
    internal const string ReportFileName = "coverage.cobertura.xml";

    /// <summary>Checks that the collector slug fits in one canonical directory component.</summary>
    internal static bool IsSafeSlug(string slug) => slug.Length is > 0 and <= 128
        && slug is not "." and not ".."
        && slug.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
}
