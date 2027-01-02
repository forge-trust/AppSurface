using System.Text.Json;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Docs.Tests;

[Collection(nameof(RepositoryRecommendationChecks))]
public sealed class RepositoryRecommendationEvaluationTests(ITestOutputHelper output, RepositoryRecommendationFixture fixture)
{
    [Fact]
    public async Task ApprovedFiveRoleCases_ShouldBeEvaluatedBeforeBroadIntegration()
    {
        var aggregator = fixture.Aggregator;
        var docs = await aggregator.GetDocsAsync();
        Assert.All((await aggregator.GetHarvestHealthAsync()).Harvesters, harvester => Assert.True(
            harvester.Status is DocHarvesterHealthStatus.Succeeded or DocHarvesterHealthStatus.ReturnedEmpty,
            $"{harvester.HarvesterType}: {harvester.Status}"));
        var sections = await aggregator.GetPublicSectionsAsync();
        var routes = DocRouteIdentityCatalog.Create(docs, new DocsUrlBuilder(fixture.Options));
        var expected = fixture.Expectations;
        Assert.Equal("maintainer-approved-before-algorithm-output", expected.GetProperty("status").GetString());
        var cases = expected.GetProperty("cases").EnumerateArray().ToArray();
        var facts = new List<DocRecommendationPageFacts>();
        foreach (var doc in docs)
        {
            if (!routes.TryGetPublicRoutePath(doc.Path, out var id)) continue;
            var section = sections.FirstOrDefault(section => section.VisiblePages.Any(page => page.Path == doc.Path));
            var sourceCase = cases.FirstOrDefault(item => item.GetProperty("sourcePath").GetString() == doc.Path);
            var details = sourceCase.ValueKind == JsonValueKind.Undefined ? null : await aggregator.GetDocDetailsAsync(doc.Path);
            var link = new DocPageLinkViewModel
            {
                Title = doc.Metadata?.Title ?? doc.Title,
                Href = DocAggregator.BuildSearchDocUrl("/docs", id),
                Summary = doc.Metadata?.Summary,
                PageTypeBadge = DocMetadataPresentation.ResolvePageTypeBadge(doc.Metadata?.PageType)
            };
            static string? Id(DocPageLinkViewModel? page) => page?.Href["/docs/".Length..];
            facts.Add(new DocRecommendationPageFacts(doc, id, link, section?.Section,
                section?.LandingDoc?.Path == doc.Path, Id(details?.PreviousPage), Id(details?.NextPage),
                details?.RelatedPages.Select(page => new DocRecommendationLink(Id(page)!, page)).ToArray()));
        }
        var result = DocRecommendationPolicy.Build(facts);
        output.WriteLine(JsonSerializer.Serialize(new
        {
            labelStatus = "maintainer-approved-before-algorithm-output",
            corpusDocuments = docs.Count,
            result.Measurements,
            cases = cases.Select(source => new
            {
                sourceId = source.GetProperty("canonicalSourceId").GetString(),
                rows = result.Pages[source.GetProperty("canonicalSourceId").GetString()!]
                    .Select(row => new { row.TargetId, row.IsAutomatic, row.PrimaryReasonCode, row.ReasonCodes, row.ReasonText })
            })
        }, new JsonSerializerOptions { WriteIndented = true }));
        Assert.Equal(5, cases.Length);
        Assert.All(result.Pages.Values, rows => Assert.InRange(rows.Count(row => row.IsAutomatic), 0, 3));
    }
}
