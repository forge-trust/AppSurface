using AngleSharp.Html.Parser;
using ForgeTrust.AppSurface.Docs.Models;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsVersionArchiveUiTests
{
    [Fact]
    public async Task Versions_ShouldRenderEncodedEditorialAliasRowsInApprovedDomOrder()
    {
        using var services = DocsViewTestHost.CreateServices(
            nameof(AppSurfaceDocsVersionArchiveUiTests), useRepositoryContentRoot: true);
        var model = new AppSurfaceDocsVersionArchiveViewModel
        {
            Heading = "Documentation versions",
            Description = "Choose a release entry.",
            PreviewHref = "/docs/next",
            VersionsHref = "/docs/versions",
            Aliases =
            [
                new AppSurfaceDocsVersionAliasArchiveEntryViewModel
                {
                    Name = "stable",
                    Label = "<script>alert(1)</script>",
                    TargetVersion = "1.2.3<svg/onload=alert(2)>",
                    SupportStateLabel = "Maintained",
                    AdvisoryLabel = "Security risk",
                    Summary = "<img src=x onerror=alert(3)>",
                    Href = "/docs/a/stable",
                    IsAvailable = true
                },
                new AppSurfaceDocsVersionAliasArchiveEntryViewModel
                {
                    Name = "broken",
                    Label = string.Empty,
                    AvailabilityMessage = "This release entry has conflicting definitions."
                }
            ],
            Versions =
            [
                new AppSurfaceDocsVersionArchiveEntryViewModel
                {
                    Version = "1.2.3",
                    Label = "Release 1.2.3",
                    Href = "/docs/v/1.2.3",
                    IsAvailable = true,
                    IsRecommended = true,
                    SupportStateLabel = "Current"
                }
            ]
        };

        var html = await DocsViewTestHost.RenderAsync(services, "/Views/Docs/Versions.cshtml", model);
        var document = new HtmlParser().ParseDocument(html);

        Assert.Equal("Documentation versions", document.QuerySelector("h1")?.TextContent.Trim());
        Assert.Equal("Named release entries", document.QuerySelector("#docs-version-aliases-heading")?.TextContent.Trim());
        Assert.Contains(document.QuerySelectorAll("a"), anchor => anchor.TextContent.Contains("Open live source docs", StringComparison.Ordinal));

        var aliasRows = document.QuerySelectorAll(".docs-version-alias-row");
        Assert.Equal(2, aliasRows.Length);
        var healthyRow = aliasRows[0];
        Assert.Empty(healthyRow.QuerySelectorAll("script, img, svg"));
        Assert.Contains("<script>alert(1)</script>", healthyRow.QuerySelector(".docs-version-alias-row__label")?.TextContent, StringComparison.Ordinal);
        Assert.Equal("stable", healthyRow.QuerySelector(".docs-version-alias-row__name")?.TextContent.Trim());

        var details = Assert.Single(healthyRow.QuerySelectorAll(".docs-version-alias-row__details"));
        Assert.Collection(
            details.Children,
            target =>
            {
                Assert.Contains("1.2.3<svg/onload=alert(2)>", target.TextContent, StringComparison.Ordinal);
                Assert.Empty(target.QuerySelectorAll("svg"));
            },
            warning => Assert.Contains("Security risk", warning.TextContent, StringComparison.Ordinal),
            explanation =>
            {
                Assert.Contains("<img src=x onerror=alert(3)>", explanation.TextContent, StringComparison.Ordinal);
                Assert.Empty(explanation.QuerySelectorAll("img"));
            });

        var healthyAction = Assert.Single(healthyRow.QuerySelectorAll(".docs-version-alias-row__action a"));
        Assert.Equal("/docs/a/stable", healthyAction.GetAttribute("href"));
        Assert.Contains("1.2.3<svg/onload=alert(2)>", healthyAction.GetAttribute("aria-label"), StringComparison.Ordinal);
        Assert.Contains("1.2.3<svg/onload=alert(2)>", healthyAction.TextContent, StringComparison.Ordinal);

        var unavailableRow = aliasRows[1];
        Assert.Equal("broken", unavailableRow.QuerySelector(".docs-version-alias-row__label")?.TextContent.Trim());
        Assert.Contains("This release entry has conflicting definitions.", unavailableRow.TextContent, StringComparison.Ordinal);
        Assert.Empty(unavailableRow.QuerySelectorAll("a"));

        var exactSectionHeading = Assert.Single(document.QuerySelectorAll("#docs-exact-releases-heading"));
        Assert.Equal("H2", exactSectionHeading.TagName);
        Assert.Equal("Exact releases", exactSectionHeading.TextContent.Trim());

        var exactSection = Assert.IsAssignableFrom<AngleSharp.Dom.IElement>(exactSectionHeading.ParentElement);
        Assert.Equal("SECTION", exactSection.TagName);
        var exactReleaseCards = exactSection.QuerySelectorAll(".docs-version-card");
        var exactReleaseCard = Assert.Single(exactReleaseCards);
        Assert.Empty(exactReleaseCard.QuerySelectorAll("h2"));
        Assert.Equal("Release 1.2.3", exactReleaseCard.QuerySelector("h3")?.TextContent.Trim());
        Assert.Equal("/docs/v/1.2.3", exactReleaseCard.QuerySelector("a")?.GetAttribute("href"));
    }
}
