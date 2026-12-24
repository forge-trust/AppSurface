using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Docs.Tests;

/// <summary>
/// Shares one immutable harvest of the checked-out Markdown corpus within this test process.
/// Each test still creates its own aggregator and cache around this read-only input.
/// </summary>
internal static class RepositoryMarkdownHarvest
{
    private static readonly Lazy<Task<IReadOnlyList<DocNode>>> Documents = new(LoadDocumentsAsync);

    /// <summary>Returns the first real harvest for these read-only repository tests. Use a fresh harvester for mutable inputs.</summary>
    internal static Task<IReadOnlyList<DocNode>> GetDocumentsAsync() => Documents.Value;

    private static async Task<IReadOnlyList<DocNode>> LoadDocumentsAsync()
    {
        var repositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var harvester = new MarkdownHarvester(NullLogger<MarkdownHarvester>.Instance);
        var documents = await harvester.HarvestAsync(repositoryRoot).ConfigureAwait(false);

        return Array.AsReadOnly(documents.ToArray());
    }
}
