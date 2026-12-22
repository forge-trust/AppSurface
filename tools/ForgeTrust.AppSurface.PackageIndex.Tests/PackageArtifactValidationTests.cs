using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace ForgeTrust.AppSurface.PackageIndex.Tests;

public sealed partial class PackageArtifactValidationTests : IDisposable
{
    private const string PackageVersion = "0.0.0-ci.42";
    private const string RequiredPackageProjectUrl = "https://appsurface.dev";

    private readonly string _repositoryRoot;

    public PackageArtifactValidationTests()
    {
        _repositoryRoot = TestPathUtils.PathUnder(Path.GetTempPath(), "PackageArtifactValidationTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_repositoryRoot);
    }

    [Fact]
    public async Task PublishPlanResolver_ThrowsWhenPublishDecisionIsMissing()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                order: 10
                use_when: Install this first.
                includes: Base web hosting.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web")
        });

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None));

        Assert.Contains("publish_decision", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublishPlanResolver_ThrowsWhenDoNotPublishReasonIsMissing()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Install this first.
                includes: Base web hosting.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Web/ForgeTrust.AppSurface.Docs.Standalone/ForgeTrust.AppSurface.Docs.Standalone.csproj
                product_family: forge_trust
                classification: proof_host
                publish_decision: do_not_publish
                order: 20
                note: Host only.
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Docs.Standalone/ForgeTrust.AppSurface.Docs.Standalone.csproj", "<Project />");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web"),
            ["Web/ForgeTrust.AppSurface.Docs.Standalone/ForgeTrust.AppSurface.Docs.Standalone.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Docs.Standalone/ForgeTrust.AppSurface.Docs.Standalone.csproj",
                "ForgeTrust.AppSurface.Docs.Standalone")
        });

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None));

        Assert.Contains("publish_reason", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublishPlanResolver_ThrowsWhenExpectedDependenciesDoNotMatchProjectReferences()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Build modules.
                includes: Core.
                does_not_include: Web.
                start_here_path: ForgeTrust.AppSurface.Core/README.md
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 20
                use_when: Install this first.
                includes: Base web hosting.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
            """);
        await WriteFileAsync("ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", "<Project />");
        await WriteFileAsync("ForgeTrust.AppSurface.Core/README.md", "# Core");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        var coreProjectPath = CombineSafeChildPath(_repositoryRoot, "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj"] = CreateMetadata(
                "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                "ForgeTrust.AppSurface.Core"),
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web",
                projectReferences: [coreProjectPath])
        });

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None));

        Assert.Contains("project references resolve to [ForgeTrust.AppSurface.Core]", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishPlanResolver_AllowsToolPackagesWithoutExpectedPackageDependencies()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Install this first.
                includes: Base web hosting.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj
                product_family: razorwire
                classification: public
                publish_decision: publish
                order: 20
                use_when: Install as a tool.
                includes: CLI command.
                does_not_include: Runtime package.
                start_here_path: Web/ForgeTrust.RazorWire.Cli/README.md
                tool_command_name: razorwire
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.RazorWire.Cli/README.md", "# CLI");
        var webProjectPath = CombineSafeChildPath(_repositoryRoot, "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web"),
            ["Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj"] = CreateMetadata(
                "Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj",
                "ForgeTrust.RazorWire.Cli",
                projectReferences: [webProjectPath],
                isTool: true)
        });

        var plan = await resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None);

        Assert.Contains(plan.Entries, entry => entry.PackageId == "ForgeTrust.RazorWire.Cli" && entry.IsTool && entry.ToolCommandName == "razorwire");
    }

    [Fact]
    public async Task PublishPlanResolver_ThrowsWhenRepositoryRootOrManifestIsMissing()
    {
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase));
        var missingRepository = CombineSafeChildPath(_repositoryRoot, "missing");
        var missingRepositoryError = await Assert.ThrowsAsync<PackageIndexException>(
            () => resolver.ResolveAsync(missingRepository, CombineSafeChildPath(missingRepository, "packages/package-index.yml"), CancellationToken.None));

        var missingManifestError = await Assert.ThrowsAsync<PackageIndexException>(
            () => resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None));

        Assert.Contains("Repository root", missingRepositoryError.Message, StringComparison.Ordinal);
        Assert.Contains("Manifest", missingManifestError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("support", "publish", "Support manifest entry")]
    [InlineData("proof_host", "publish", "Proof-host manifest entry")]
    [InlineData("excluded", "support_publish", "Excluded manifest entry")]
    public async Task PublishPlanResolver_ThrowsWhenPublishDecisionDoesNotMatchClassification(
        string classification,
        string publishDecision,
        string expectedMessage)
    {
        await WriteFileAsync("packages/package-index.yml",
            $$"""
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Install this first.
                includes: Base web hosting.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Console/ForgeTrust.AppSurface.Console/ForgeTrust.AppSurface.Console.csproj
                product_family: appsurface
                classification: {{classification}}
                publish_decision: {{publishDecision}}
                order: 20
                note: Internal package surface.
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Console/ForgeTrust.AppSurface.Console/ForgeTrust.AppSurface.Console.csproj", "<Project />");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web"),
            ["Console/ForgeTrust.AppSurface.Console/ForgeTrust.AppSurface.Console.csproj"] = CreateMetadata(
                "Console/ForgeTrust.AppSurface.Console/ForgeTrust.AppSurface.Console.csproj",
                "ForgeTrust.AppSurface.Console")
        });

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None));

        Assert.Contains(expectedMessage, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishPlanResolver_OmitsPublicEntryHeldFromPublishing()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: do_not_publish
                publish_reason: Held until provider conformance evidence is available.
                order: 10
                use_when: Install this first.
                includes: Base web hosting.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web")
        });

        var plan = await resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None);

        Assert.Empty(plan.Entries);
    }

    [Fact]
    public async Task PublishPlanResolver_OmitsHeldPublicToolWithoutRequiringCommandName()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 5
                use_when: Build a web app.
                includes: Web host.
                does_not_include: Preview tooling.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Cli/ForgeTrust.AppSurface.Preview/ForgeTrust.AppSurface.Preview.csproj
                product_family: appsurface
                classification: public
                publish_decision: do_not_publish
                publish_reason: Held until provider conformance evidence is available.
                order: 10
                use_when: Exercise source-only preview tooling.
                includes: Preview command contracts.
                does_not_include: A published tool.
                start_here_path: Cli/ForgeTrust.AppSurface.Preview/README.md
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Cli/ForgeTrust.AppSurface.Preview/ForgeTrust.AppSurface.Preview.csproj", "<Project />");
        await WriteFileAsync("Cli/ForgeTrust.AppSurface.Preview/README.md", "# Preview tool");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web"),
            ["Cli/ForgeTrust.AppSurface.Preview/ForgeTrust.AppSurface.Preview.csproj"] = CreateMetadata(
                "Cli/ForgeTrust.AppSurface.Preview/ForgeTrust.AppSurface.Preview.csproj",
                "ForgeTrust.AppSurface.Preview",
                isTool: true)
        });

        var plan = await resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None);

        var published = Assert.Single(plan.Entries);
        Assert.Equal("ForgeTrust.AppSurface.Web", published.PackageId);
        Assert.DoesNotContain(plan.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Preview");
    }

    [Fact]
    public async Task DurablePublicationHold_OmitsBothPublicPreviewPackagesFromPublishPlan()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 5
                use_when: Build a web app.
                includes: Web host.
                does_not_include: Durable runtime.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj
                product_family: appsurface
                classification: public
                publish_decision: do_not_publish
                publish_reason: Held for PostgreSQL provider evidence.
                order: 10
                use_when: Author durable contracts.
                includes: Adopter contracts.
                does_not_include: Runtime.
                start_here_path: Durable/ForgeTrust.AppSurface.Durable/README.md
              - project: Durable/ForgeTrust.AppSurface.Durable.Provider/ForgeTrust.AppSurface.Durable.Provider.csproj
                product_family: appsurface
                classification: public
                publish_decision: do_not_publish
                publish_reason: Held for PostgreSQL provider evidence.
                order: 20
                use_when: Implement a runtime provider.
                includes: Provider SPI.
                does_not_include: Storage implementation.
                start_here_path: Durable/ForgeTrust.AppSurface.Durable.Provider/README.md
                expected_dependency_package_ids:
                  - ForgeTrust.AppSurface.Durable
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj", "<Project />");
        await WriteFileAsync("Durable/ForgeTrust.AppSurface.Durable/README.md", "# Durable");
        await WriteFileAsync("Durable/ForgeTrust.AppSurface.Durable.Provider/ForgeTrust.AppSurface.Durable.Provider.csproj", "<Project />");
        await WriteFileAsync("Durable/ForgeTrust.AppSurface.Durable.Provider/README.md", "# Provider");
        var durableProjectPath = CombineSafeChildPath(
            _repositoryRoot,
            "Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web"),
            ["Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj"] = CreateMetadata(
                "Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj",
                "ForgeTrust.AppSurface.Durable"),
            ["Durable/ForgeTrust.AppSurface.Durable.Provider/ForgeTrust.AppSurface.Durable.Provider.csproj"] = CreateMetadata(
                "Durable/ForgeTrust.AppSurface.Durable.Provider/ForgeTrust.AppSurface.Durable.Provider.csproj",
                "ForgeTrust.AppSurface.Durable.Provider",
                projectReferences: [durableProjectPath])
        });

        var plan = await resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None);

        var published = Assert.Single(plan.Entries);
        Assert.Equal("ForgeTrust.AppSurface.Web", published.PackageId);
        Assert.DoesNotContain(plan.Entries, entry => entry.PackageId.StartsWith("ForgeTrust.AppSurface.Durable", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DurablePublicPreview_CheckedInManifestIncludesAllDurablePackagesInActualPublishPlan()
    {
        var repositoryRoot = GetRepositoryRoot();
        var manifestPath = CombineSafeChildPath(repositoryRoot, "packages/package-index.yml");
        var manifest = await new PackageManifestLoader().LoadAsync(manifestPath, CancellationToken.None);
        var durableEntries = manifest.Packages
            .Where(entry => entry.Project is
                "Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj" or
                "Durable/ForgeTrust.AppSurface.Durable.Provider/ForgeTrust.AppSurface.Durable.Provider.csproj" or
                "Durable/ForgeTrust.AppSurface.Durable.PostgreSql/ForgeTrust.AppSurface.Durable.PostgreSql.csproj")
            .ToArray();

        Assert.Equal(3, durableEntries.Length);
        Assert.All(durableEntries, entry =>
        {
            Assert.Equal(PackagePublishDecision.Publish, entry.PublishDecision);
            Assert.Null(entry.PublishReason);
        });

        var plan = await new PackagePublishPlanResolver(
            new PackageProjectScanner(),
            new DotNetProjectMetadataProvider(),
            new PackageManifestLoader()).ResolveAsync(repositoryRoot, manifestPath, CancellationToken.None);

        Assert.Contains(plan.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Durable");
        Assert.Contains(plan.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Durable.Provider");
        Assert.Contains(plan.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Durable.PostgreSql");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DocsPublishPlan_IncludesReleaseContractsTransitivePackage()
    {
        var repositoryRoot = GetRepositoryRoot();
        var manifestPath = CombineSafeChildPath(repositoryRoot, "packages/package-index.yml");
        var plan = await new PackagePublishPlanResolver(
            new PackageProjectScanner(),
            new DotNetProjectMetadataProvider(),
            new PackageManifestLoader()).ResolveAsync(repositoryRoot, manifestPath, CancellationToken.None);

        var releaseContracts = Assert.Single(plan.Entries, entry =>
            entry.PackageId == "ForgeTrust.AppSurface.ReleaseContracts");
        Assert.Equal(PackagePublishDecision.SupportPublish, releaseContracts.Decision);

        var docs = Assert.Single(plan.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Docs");
        Assert.Contains("ForgeTrust.AppSurface.ReleaseContracts", docs.ExpectedDependencyPackageIds, StringComparer.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DurablePublicationHold_FocusedResolverOmitsHeldPackages()
    {

        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 1
                use_when: Host an AppSurface web application.
                includes: Core web hosting contracts.
                does_not_include: Durable runtime services.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj
                product_family: appsurface
                classification: public
                publish_decision: do_not_publish
                publish_reason: PostgreSQL provider milestone is not yet sufficient for publication.
                order: 10
                use_when: Add durable work contracts.
                includes: Durable authoring contracts.
                does_not_include: A runtime implementation.
                start_here_path: Durable/ForgeTrust.AppSurface.Durable/README.md
              - project: Durable/ForgeTrust.AppSurface.Durable.Provider/ForgeTrust.AppSurface.Durable.Provider.csproj
                product_family: appsurface
                classification: public
                publish_decision: do_not_publish
                publish_reason: PostgreSQL provider milestone is not yet sufficient for publication.
                order: 20
                use_when: Implement a durable provider.
                includes: Provider contracts.
                does_not_include: A storage implementation.
                start_here_path: Durable/ForgeTrust.AppSurface.Durable.Provider/README.md
                expected_dependency_package_ids:
                  - ForgeTrust.AppSurface.Durable
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj", "<Project />");
        await WriteFileAsync("Durable/ForgeTrust.AppSurface.Durable/README.md", "# Durable");
        await WriteFileAsync("Durable/ForgeTrust.AppSurface.Durable.Provider/ForgeTrust.AppSurface.Durable.Provider.csproj", "<Project />");
        await WriteFileAsync("Durable/ForgeTrust.AppSurface.Durable.Provider/README.md", "# Durable Provider");
        var durableProjectPath = CombineSafeChildPath(
            _repositoryRoot,
            "Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj");

        var plan = await CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web"),
            ["Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj"] = CreateMetadata(
                "Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj",
                "ForgeTrust.AppSurface.Durable"),
            ["Durable/ForgeTrust.AppSurface.Durable.Provider/ForgeTrust.AppSurface.Durable.Provider.csproj"] = CreateMetadata(
                "Durable/ForgeTrust.AppSurface.Durable.Provider/ForgeTrust.AppSurface.Durable.Provider.csproj",
                "ForgeTrust.AppSurface.Durable.Provider",
                projectReferences: [durableProjectPath])
        }).ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None);

        var publishedWebPackage = Assert.Single(plan.Entries);
        Assert.Equal("ForgeTrust.AppSurface.Web", publishedWebPackage.PackageId);
        Assert.DoesNotContain(plan.Entries, entry =>
            entry.PackageId is "ForgeTrust.AppSurface.Durable" or "ForgeTrust.AppSurface.Durable.Provider");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DurablePublicPreview_CheckedInProjectsExposePackableMetadata()
    {
        var repositoryRoot = GetRepositoryRoot();
        var metadataProvider = new DotNetProjectMetadataProvider();

        var metadata = await Task.WhenAll(
            metadataProvider.GetMetadataAsync(
                repositoryRoot,
                "Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj",
                CancellationToken.None),
            metadataProvider.GetMetadataAsync(
                repositoryRoot,
                "Durable/ForgeTrust.AppSurface.Durable.Provider/ForgeTrust.AppSurface.Durable.Provider.csproj",
                CancellationToken.None),
            metadataProvider.GetMetadataAsync(
                repositoryRoot,
                "Durable/ForgeTrust.AppSurface.Durable.PostgreSql/ForgeTrust.AppSurface.Durable.PostgreSql.csproj",
                CancellationToken.None));

        var durableMetadata = metadata[0];
        Assert.Equal("ForgeTrust.AppSurface.Durable", durableMetadata.PackageId);
        Assert.Equal("net10.0", durableMetadata.TargetFramework);
        Assert.True(durableMetadata.IsPackable);
        Assert.False(durableMetadata.IsTool);
        Assert.Equal("Library", durableMetadata.OutputType);

        var providerMetadata = metadata[1];
        Assert.Equal("ForgeTrust.AppSurface.Durable.Provider", providerMetadata.PackageId);
        Assert.Equal("net10.0", providerMetadata.TargetFramework);
        Assert.True(providerMetadata.IsPackable);
        Assert.False(providerMetadata.IsTool);
        Assert.Equal("Library", providerMetadata.OutputType);
        var durableProjectPath = CombineSafeChildPath(
            repositoryRoot,
            "Durable/ForgeTrust.AppSurface.Durable/ForgeTrust.AppSurface.Durable.csproj");
        Assert.Contains(providerMetadata.ProjectReferences, path =>
            string.Equals(path, durableProjectPath, StringComparison.OrdinalIgnoreCase));

        var postgreSqlMetadata = metadata[2];
        Assert.Equal("ForgeTrust.AppSurface.Durable.PostgreSql", postgreSqlMetadata.PackageId);
        Assert.Equal("net10.0", postgreSqlMetadata.TargetFramework);
        Assert.True(postgreSqlMetadata.IsPackable);
        Assert.False(postgreSqlMetadata.IsTool);
        Assert.Equal("Library", postgreSqlMetadata.OutputType);
        Assert.Contains(postgreSqlMetadata.ProjectReferences, path =>
            string.Equals(path, durableProjectPath, StringComparison.OrdinalIgnoreCase));
        var durableProviderProjectPath = CombineSafeChildPath(
            repositoryRoot,
            "Durable/ForgeTrust.AppSurface.Durable.Provider/ForgeTrust.AppSurface.Durable.Provider.csproj");
        Assert.Contains(postgreSqlMetadata.ProjectReferences, path =>
            string.Equals(path, durableProviderProjectPath, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PublishPlanResolver_ThrowsWhenPublicEntryUsesSupportPublish()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: support_publish
                order: 10
                use_when: Install this first.
                includes: Base web hosting.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web")
        });

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None));

        Assert.Contains("Public manifest entry", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishPlanResolver_OrdersPackageDependenciesDeterministically()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj
                product_family: appsurface
                classification: support
                publish_decision: support_publish
                order: 10
                note: Shared dependency package.
              - project: Web/ForgeTrust.AppSurface.Web.OpenApi/ForgeTrust.AppSurface.Web.OpenApi.csproj
                product_family: appsurface
                classification: support
                publish_decision: support_publish
                order: 20
                note: Optional OpenAPI dependency package.
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 30
                use_when: Install this first.
                includes: Base web hosting.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
                expected_dependency_package_ids:
                  - ForgeTrust.AppSurface.Web.OpenApi
                  - ForgeTrust.AppSurface.Core
            """);
        await WriteFileAsync("ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", "<Project />");
        await WriteFileAsync("ForgeTrust.AppSurface.Core/README.md", "# Core");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web.OpenApi/ForgeTrust.AppSurface.Web.OpenApi.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web.OpenApi/README.md", "# OpenAPI");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        var coreProjectPath = CombineSafeChildPath(_repositoryRoot, "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj");
        var openApiProjectPath = CombineSafeChildPath(_repositoryRoot, "Web/ForgeTrust.AppSurface.Web.OpenApi/ForgeTrust.AppSurface.Web.OpenApi.csproj");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj"] = CreateMetadata(
                "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                "ForgeTrust.AppSurface.Core"),
            ["Web/ForgeTrust.AppSurface.Web.OpenApi/ForgeTrust.AppSurface.Web.OpenApi.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web.OpenApi/ForgeTrust.AppSurface.Web.OpenApi.csproj",
                "ForgeTrust.AppSurface.Web.OpenApi"),
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web",
                projectReferences: [openApiProjectPath, coreProjectPath])
        });

        var plan = await resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None);

        var webEntry = Assert.Single(plan.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Web");
        Assert.Equal(["ForgeTrust.AppSurface.Core", "ForgeTrust.AppSurface.Web.OpenApi"], webEntry.ExpectedDependencyPackageIds);
    }

    [Fact]
    public void PackageArtifactValidator_AcceptsToolPackageType()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.RazorWire.Cli",
            PackageVersion,
            EmptyDependencies,
            packageTypes: ["DotnetTool"],
            toolCommandNames: ["razorwire"]);

        var report = new PackageArtifactValidator().Validate(
            new PackagePublishPlan([
                new PackagePublishPlanEntry(
                    "Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj",
                    "ForgeTrust.RazorWire.Cli",
                    PackagePublishDecision.Publish,
                    [],
                    IsTool: true,
                    ToolCommandName: "razorwire")
            ]),
            artifactDirectory,
            PackageVersion);

        var entry = Assert.Single(report.Entries);
        Assert.Equal("razorwire", entry.ToolCommandName);
        var markdown = PackageArtifactReportRenderer.RenderMarkdown(report);
        Assert.Contains("| Package | Project | Decision | ToolCommand | Expected package dependencies |", markdown, StringComparison.Ordinal);
        Assert.Contains("| `ForgeTrust.RazorWire.Cli` | `Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj` | `publish` | `razorwire` | none |", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_AcceptsStablePackageVersion()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            "0.1.0",
            EmptyDependencies);

        var report = new PackageArtifactValidator().Validate(
            new PackagePublishPlan([
                new PackagePublishPlanEntry(
                    "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                    "ForgeTrust.AppSurface.Web",
                    PackagePublishDecision.Publish,
                    [],
                    IsTool: false)
            ]),
            artifactDirectory,
            "0.1.0");

        var entry = Assert.Single(report.Entries);
        Assert.Equal("0.1.0", report.PackageVersion);
        Assert.Equal("ForgeTrust.AppSurface.Web", entry.PackageId);
    }

    [Theory]
    [InlineData("0.0.0-ci.42", false)]
    [InlineData("[0.0.0-ci.42, )", false)]
    [InlineData("[0.0.0-ci.41]", false)]
    [InlineData("[0.0.0-ci.42, 0.0.0-ci.43)", false)]
    [InlineData("[0.0.0-ci.42]", true)]
    public void PackageArtifactValidator_RequiresExactCoordinatedCoverageEngineDependency(string dependencyRange, bool expectedToPass)
    {
        const string facadeId = "ForgeTrust.AppSurface.Coverage";
        const string engineId = "ForgeTrust.AppSurface.Evidence.Coverage";
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(artifactDirectory, facadeId, PackageVersion,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [engineId] = dependencyRange });

        var plan = new PackagePublishPlan([
            new PackagePublishPlanEntry(
                "Coverage/ForgeTrust.AppSurface.Coverage/ForgeTrust.AppSurface.Coverage.csproj",
                facadeId,
                PackagePublishDecision.Publish,
                [engineId],
                IsTool: false)
        ]);

        if (expectedToPass)
        {
            var report = new PackageArtifactValidator().Validate(plan, artifactDirectory, PackageVersion);
            Assert.Equal(facadeId, Assert.Single(report.Entries).PackageId);
            return;
        }

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(plan, artifactDirectory, PackageVersion));
        Assert.Contains("exact coordinated dependency", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RequiresCanonicalReleaseGuidanceInPackedReadme()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            PackageVersion,
            EmptyDependencies,
            readmeContent: $"{ReleaseGuidanceRenderer.BeginMarker}\n## Release Guidance\n[chooser]({ReleaseGuidanceRenderer.PackageChooserUrl}) [hub]({ReleaseGuidanceRenderer.ReleaseHubUrl})\n{ReleaseGuidanceRenderer.EndMarker}");

        var plan = new PackagePublishPlan([
            new PackagePublishPlanEntry(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web",
                PackagePublishDecision.Publish,
                [],
                IsTool: false,
                ReleaseGuidanceVariant: "default")
        ]);

        var report = new PackageArtifactValidator().Validate(plan, artifactDirectory, PackageVersion);

        Assert.Single(report.Entries);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsPackagedReadmeWithoutCanonicalReleaseGuidance()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(artifactDirectory, "ForgeTrust.AppSurface.Web", PackageVersion, EmptyDependencies);

        var plan = new PackagePublishPlan([
            new PackagePublishPlanEntry(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web",
                PackagePublishDecision.Publish,
                [],
                IsTool: false,
                ReleaseGuidanceVariant: "default")
        ]);

        var error = Assert.Throws<PackageIndexException>(() => new PackageArtifactValidator().Validate(plan, artifactDirectory, PackageVersion));

        Assert.Contains("ASPKG145", error.Message, StringComparison.Ordinal);
        Assert.Contains("release-guidance contract", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsPackagedReadmeWithDuplicateReleaseGuidanceMarkers()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            PackageVersion,
            EmptyDependencies,
            readmeContent: $"{ReleaseGuidanceRenderer.BeginMarker}\n## Release Guidance\n[chooser]({ReleaseGuidanceRenderer.PackageChooserUrl}) [hub]({ReleaseGuidanceRenderer.ReleaseHubUrl})\n{ReleaseGuidanceRenderer.EndMarker}\n{ReleaseGuidanceRenderer.BeginMarker}\n{ReleaseGuidanceRenderer.EndMarker}");

        var plan = new PackagePublishPlan([
            new PackagePublishPlanEntry(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web",
                PackagePublishDecision.Publish,
                [],
                IsTool: false,
                ReleaseGuidanceVariant: "default")
        ]);

        var error = Assert.Throws<PackageIndexException>(() => new PackageArtifactValidator().Validate(plan, artifactDirectory, PackageVersion));

        Assert.Contains("ASPKG145", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsCanonicalReleaseLinksOutsideManagedRegion()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            PackageVersion,
            EmptyDependencies,
            readmeContent: $"{ReleaseGuidanceRenderer.BeginMarker}\n## Release Guidance\n{ReleaseGuidanceRenderer.EndMarker}\n[chooser]({ReleaseGuidanceRenderer.PackageChooserUrl}) [hub]({ReleaseGuidanceRenderer.ReleaseHubUrl})");

        var plan = new PackagePublishPlan([
            new PackagePublishPlanEntry(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web",
                PackagePublishDecision.Publish,
                [],
                IsTool: false,
                ReleaseGuidanceVariant: "default")
        ]);

        var error = Assert.Throws<PackageIndexException>(() => new PackageArtifactValidator().Validate(plan, artifactDirectory, PackageVersion));

        Assert.Contains("ASPKG145", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsReleaseGuidanceOnlyInsideMarkdownFence()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            PackageVersion,
            EmptyDependencies,
            readmeContent: $"```markdown\n{ReleaseGuidanceRenderer.BeginMarker}\n## Release Guidance\n[chooser]({ReleaseGuidanceRenderer.PackageChooserUrl}) [hub]({ReleaseGuidanceRenderer.ReleaseHubUrl})\n{ReleaseGuidanceRenderer.EndMarker}\n```");

        var plan = new PackagePublishPlan([
            new PackagePublishPlanEntry(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web",
                PackagePublishDecision.Publish,
                [],
                IsTool: false,
                ReleaseGuidanceVariant: "default")
        ]);

        var error = Assert.Throws<PackageIndexException>(() => new PackageArtifactValidator().Validate(plan, artifactDirectory, PackageVersion));

        Assert.Contains("ASPKG145", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsCanonicalReleaseLinksOnlyInsideManagedRegionFence()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            PackageVersion,
            EmptyDependencies,
            readmeContent: $"{ReleaseGuidanceRenderer.BeginMarker}\n## Release Guidance\n```markdown\n[chooser]({ReleaseGuidanceRenderer.PackageChooserUrl}) [hub]({ReleaseGuidanceRenderer.ReleaseHubUrl})\n```\n{ReleaseGuidanceRenderer.EndMarker}");

        var plan = new PackagePublishPlan([
            new PackagePublishPlanEntry(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web",
                PackagePublishDecision.Publish,
                [],
                IsTool: false,
                ReleaseGuidanceVariant: "default")
        ]);

        var error = Assert.Throws<PackageIndexException>(() => new PackageArtifactValidator().Validate(plan, artifactDirectory, PackageVersion));

        Assert.Contains("ASPKG145", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("chooser")]
    [InlineData("release hub")]
    public void PackageArtifactValidator_RejectsPackagedReadmeWithDuplicateCanonicalReleaseLink(string duplicateLink)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var chooserLinks = string.Equals(duplicateLink, "chooser", StringComparison.Ordinal)
            ? $"[chooser]({ReleaseGuidanceRenderer.PackageChooserUrl}) [chooser again]({ReleaseGuidanceRenderer.PackageChooserUrl})"
            : $"[chooser]({ReleaseGuidanceRenderer.PackageChooserUrl})";
        var releaseHubLinks = string.Equals(duplicateLink, "release hub", StringComparison.Ordinal)
            ? $"[hub]({ReleaseGuidanceRenderer.ReleaseHubUrl}) [hub again]({ReleaseGuidanceRenderer.ReleaseHubUrl})"
            : $"[hub]({ReleaseGuidanceRenderer.ReleaseHubUrl})";
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            PackageVersion,
            EmptyDependencies,
            readmeContent: $"{ReleaseGuidanceRenderer.BeginMarker}\n## Release Guidance\n{chooserLinks} {releaseHubLinks}\n{ReleaseGuidanceRenderer.EndMarker}");

        var plan = new PackagePublishPlan([
            new PackagePublishPlanEntry(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web",
                PackagePublishDecision.Publish,
                [],
                IsTool: false,
                ReleaseGuidanceVariant: "default")
        ]);

        var error = Assert.Throws<PackageIndexException>(() => new PackageArtifactValidator().Validate(plan, artifactDirectory, PackageVersion));

        Assert.Contains("ASPKG145", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("HtmlSanitizer", "[9.1.949-beta]")]
    [InlineData("AngleSharp.Css", "[1.0.0-beta.216]")]
    public void PackageArtifactValidator_RejectsPrereleaseDocsDependencyFromStablePackage(
        string dependencyId,
        string dependencyVersion)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [dependencyId] = dependencyVersion
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains("ASPKG139", error.Message, StringComparison.Ordinal);
        Assert.Contains(dependencyId, error.Message, StringComparison.Ordinal);
        Assert.Contains(dependencyVersion, error.Message, StringComparison.Ordinal);
        Assert.Contains("Problem:", error.Message, StringComparison.Ordinal);
        Assert.Contains("Cause:", error.Message, StringComparison.Ordinal);
        Assert.Contains("Fix:", error.Message, StringComparison.Ordinal);
        Assert.Contains("exact reviewed parser and sanitizer identities", error.Message, StringComparison.Ordinal);
        Assert.Contains("Central Package Management catalog", error.Message, StringComparison.Ordinal);
        Assert.Contains("Docs: https://github.com/forge-trust/AppSurface/issues/682", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("AngleSharp")]
    [InlineData("AngleSharp.Css")]
    [InlineData("HtmlSanitizer")]
    public void PackageArtifactValidator_RejectsMissingRequiredDocsDependencyFromStablePackage(string missingDependencyId)
    {
        var dependencies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AngleSharp"] = "[1.11.3]",
            ["AngleSharp.Css"] = "[1.6.1]",
            ["HtmlSanitizer"] = "[11.0.103]"
        };
        dependencies.Remove(missingDependencyId);
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(artifactDirectory, "ForgeTrust.AppSurface.Docs", "1.0.0", dependencies);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains("ASPKG139", error.Message, StringComparison.Ordinal);
        Assert.Contains($"'{missingDependencyId}' at '<missing>'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsVersionlessRequiredDocsDependencyFromStablePackage()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            EmptyDependencies,
            dependencyXml: """
                <dependencies>
                  <dependency id="AngleSharp" version="[1.11.3]" />
                  <dependency id="AngleSharp.Css" />
                  <dependency id="HtmlSanitizer" version="[11.0.103]" />
                </dependencies>
                """);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains("'AngleSharp.Css' at '<versionless>'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsStableDocsPackageWithoutDependencyContainer()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            EmptyDependencies,
            dependencyXml: string.Empty);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains("container 'root/default' declares 'AngleSharp' at '<missing>'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsStableDocsDependencyWithoutIdentityOrVersion()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            EmptyDependencies,
            dependencyXml: "<dependencies><dependency /></dependencies>");

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains("container 'root/default' declares 'HtmlSanitizer' at '<missing>'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsWrongExactAngleSharpVersionFromStablePackage()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["AngleSharp"] = "[0.17.1]",
                ["AngleSharp.Css"] = "[1.6.1]",
                ["HtmlSanitizer"] = "[11.0.103]"
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains("'AngleSharp' at '[0.17.1]'", error.Message, StringComparison.Ordinal);
        Assert.Contains("expected '[1.11.3]'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("AngleSharp", "[1.7.1]", "[1.11.3]")]
    [InlineData("AngleSharp.Css", "[1.0.1]", "[1.6.1]")]
    [InlineData("HtmlSanitizer", "[9.2.995]", "[11.0.103]")]
    public void PackageArtifactValidator_RejectsPreviousExactDocsDependencyVersions(
        string dependencyId,
        string previousVersion,
        string expectedVersion)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var dependencies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AngleSharp"] = "[1.11.3]",
            ["AngleSharp.Css"] = "[1.6.1]",
            ["HtmlSanitizer"] = "[11.0.103]"
        };
        dependencies[dependencyId] = previousVersion;
        WritePackage(artifactDirectory, "ForgeTrust.AppSurface.Docs", "1.0.0", dependencies);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains($"'{dependencyId}' at '{previousVersion}'", error.Message, StringComparison.Ordinal);
        Assert.Contains($"expected '{expectedVersion}'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1.11.3+")]
    [InlineData("1.11.3,2.0.0)")]
    [InlineData("[1.11.3,2.0.0")]
    [InlineData("[1.11.3,2.0.0,3.0.0)")]
    [InlineData("[1.x,2.0.0)")]
    [InlineData("1..2")]
    [InlineData("[1.11.3,nope)")]
    [InlineData("[2.0.0,1.11.3)")]
    [InlineData("[1.11.3)")]
    [InlineData("(1.11.3)")]
    [InlineData("1")]
    [InlineData("1.5.x")]
    [InlineData("1.7.1.3.4")]
    public void PackageArtifactValidator_RejectsMalformedAngleSharpRangeFromStablePackage(
        string angleSharpVersion)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["AngleSharp"] = angleSharpVersion,
                ["AngleSharp.Css"] = "[1.6.1]",
                ["HtmlSanitizer"] = "[11.0.103]"
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains($"'AngleSharp' at '{angleSharpVersion}'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1.11.3")]
    [InlineData("1.7.1.3")]
    [InlineData("[1.11.3,1.11.3]")]
    [InlineData("[1.11.3,)")]
    [InlineData("(1.11.3,2.0.0)")]
    [InlineData(" [1.11.3]")]
    public void PackageArtifactValidator_RejectsNonExactAngleSharpVersionFromStablePackage(
        string angleSharpVersion)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["AngleSharp"] = angleSharpVersion,
                ["AngleSharp.Css"] = "[1.6.1]",
                ["HtmlSanitizer"] = "[11.0.103]"
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains($"'AngleSharp' at '{angleSharpVersion}'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsPrereleaseDocsDependencyFromAnyDependencyGroup()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            EmptyDependencies,
            dependencyXml: """
                <dependencies>
                  <group targetFramework="net10.0">
                    <dependency id="HtmlSanitizer" version="[9.2.0]" />
                  </group>
                  <group targetFramework="net9.0">
                    <dependency id="HtmlSanitizer" version="[9.1.949-beta]" />
                  </group>
                </dependencies>
                """);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains("HtmlSanitizer", error.Message, StringComparison.Ordinal);
        Assert.Contains("[9.1.949-beta]", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ReportsEveryNonStableDocsDependencyDeterministically()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["HtmlSanitizer"] = "not-a-version",
                ["AngleSharp.Css"] = "[1.0.0-beta.216]"
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        var cssIndex = error.Message.IndexOf("'AngleSharp.Css'", StringComparison.Ordinal);
        var sanitizerIndex = error.Message.IndexOf("'HtmlSanitizer'", StringComparison.Ordinal);
        Assert.True(cssIndex >= 0);
        Assert.True(sanitizerIndex > cssIndex);
        Assert.Contains("not-a-version", error.Message, StringComparison.Ordinal);
        Assert.Contains("non-exact parser and sanitizer graph", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_AllowsPrereleaseDocsDependenciesForPreviewPackage()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0-preview.1",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["HtmlSanitizer"] = "[9.1.949-beta]",
                ["AngleSharp.Css"] = "[1.0.0-beta.216]"
            });

        var report = new PackageArtifactValidator().Validate(
            CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
            artifactDirectory,
            "1.0.0-preview.1");

        Assert.Single(report.Entries);
    }

    [Fact]
    public void PackageArtifactValidator_AllowsStableDocsDependencyGraphForStablePackage()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["AngleSharp"] = "[1.11.3]",
                ["HtmlSanitizer"] = "[11.0.103]",
                ["AngleSharp.Css"] = "[1.6.1]"
            });

        var report = new PackageArtifactValidator().Validate(
            CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
            artifactDirectory,
            "1.0.0");

        Assert.Single(report.Entries);
    }

    [Fact]
    public void PackageArtifactValidator_DoesNotApplyStableGraphRulesToPreviewDocsPackage()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0-preview.1",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["AngleSharp"] = "[1.5.2]",
                ["HtmlSanitizer"] = "[9.1.949-beta]",
                ["AngleSharp.Css"] = "[1.0.0-beta.216]"
            });

        var report = new PackageArtifactValidator().Validate(
            CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
            artifactDirectory,
            "1.0.0-preview.1");

        Assert.Single(report.Entries);
    }

    [Fact]
    public void PackageArtifactValidator_AllowsExactStableDocsDependencyGraphInEveryTargetFrameworkGroup()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            EmptyDependencies,
            dependencyXml: """
                <dependencies>
                  <group targetFramework="net10.0">
                    <dependency id="AngleSharp" version="[1.11.3]" />
                    <dependency id="AngleSharp.Css" version="[1.6.1]" />
                    <dependency id="HtmlSanitizer" version="[11.0.103]" />
                  </group>
                  <group targetFramework="net9.0">
                    <dependency id="AngleSharp" version="[1.11.3]" />
                    <dependency id="AngleSharp.Css" version="[1.6.1]" />
                    <dependency id="HtmlSanitizer" version="[11.0.103]" />
                  </group>
                </dependencies>
                """);

        var report = new PackageArtifactValidator().Validate(
            CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
            artifactDirectory,
            "1.0.0");

        Assert.Single(report.Entries);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsStableDocsDependencyMissingFromOneTargetFrameworkGroup()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            EmptyDependencies,
            dependencyXml: """
                <dependencies>
                  <group targetFramework="net10.0">
                    <dependency id="AngleSharp" version="[1.11.3]" />
                    <dependency id="AngleSharp.Css" version="[1.6.1]" />
                    <dependency id="HtmlSanitizer" version="[11.0.103]" />
                  </group>
                  <group targetFramework="net9.0">
                    <dependency id="AngleSharp" version="[1.11.3]" />
                    <dependency id="HtmlSanitizer" version="[11.0.103]" />
                  </group>
                </dependencies>
                """);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains("group[targetFramework=\"net9.0\"]", error.Message, StringComparison.Ordinal);
        Assert.Contains("'AngleSharp.Css' at '<missing>' (expected '[1.6.1]')", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsMixedRootAndGroupedStableDocsDependencies()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            EmptyDependencies,
            dependencyXml: """
                <dependencies>
                  <dependency id="AngleSharp" version="[1.11.3]" />
                  <group targetFramework="net10.0">
                    <dependency id="AngleSharp" version="[1.11.3]" />
                    <dependency id="AngleSharp.Css" version="[1.6.1]" />
                    <dependency id="HtmlSanitizer" version="[11.0.103]" />
                  </group>
                </dependencies>
                """);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains("'<container-shape>' at '<mixed-root-and-group>'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsDuplicateExactStableDocsDependency()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            EmptyDependencies,
            dependencyXml: """
                <dependencies>
                  <dependency id="AngleSharp" version="[1.11.3]" />
                  <dependency id="AngleSharp" version="[1.11.3]" />
                  <dependency id="AngleSharp.Css" version="[1.6.1]" />
                  <dependency id="HtmlSanitizer" version="[11.0.103]" />
                </dependencies>
                """);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains("'AngleSharp' at '<duplicate:2>' (expected '[1.11.3]')", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsStableDocsDependencyGroupWithoutTargetFramework()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            EmptyDependencies,
            dependencyXml: """
                <dependencies>
                  <group>
                    <dependency id="AngleSharp" version="[1.11.3]" />
                    <dependency id="AngleSharp.Css" version="[1.6.1]" />
                    <dependency id="HtmlSanitizer" version="[11.0.103]" />
                  </group>
                </dependencies>
                """);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains("'<targetFramework>' at '<missing>'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsDuplicateStableDocsTargetFrameworkGroups()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Docs",
            "1.0.0",
            EmptyDependencies,
            dependencyXml: """
                <dependencies>
                  <group targetFramework="net10.0">
                    <dependency id="AngleSharp" version="[1.11.3]" />
                    <dependency id="AngleSharp.Css" version="[1.6.1]" />
                    <dependency id="HtmlSanitizer" version="[11.0.103]" />
                  </group>
                  <group targetFramework="net10.0">
                    <dependency id="AngleSharp" version="[1.11.3]" />
                    <dependency id="AngleSharp.Css" version="[1.6.1]" />
                    <dependency id="HtmlSanitizer" version="[11.0.103]" />
                  </group>
                </dependencies>
                """);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateSinglePackagePlan("ForgeTrust.AppSurface.Docs"),
                artifactDirectory,
                "1.0.0"));

        Assert.Contains("'<targetFramework>' at 'net10.0' (expected 'a unique target framework')", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_DoesNotApplyDocsGuardToUnrelatedPackage()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            "1.0.0",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["HtmlSanitizer"] = "[9.1.949-beta]",
                ["AngleSharp.Css"] = "[1.0.0-beta.216]"
            });

        var report = new PackageArtifactValidator().Validate(
            CreateSinglePackagePlan("ForgeTrust.AppSurface.Web"),
            artifactDirectory,
            "1.0.0");

        Assert.Single(report.Entries);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenToolSettingsCommandDoesNotMatchPlan()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            packageTypes: ["DotnetTool"],
            toolCommandNames: ["wrong-command"]);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: true,
                        ToolCommandName: "appsurface")
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("expected command 'appsurface'", error.Message, StringComparison.Ordinal);
        Assert.Contains("wrong-command", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenAnyToolSettingsFileDoesNotDeclareExpectedCommand()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            packageTypes: ["DotnetTool"],
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net9.0/any/DotnetToolSettings.xml"] = Encoding.UTF8.GetBytes(CreateDotNetToolSettings(["wrong-command"])),
                ["tools/net10.0/any/DotnetToolSettings.xml"] = Encoding.UTF8.GetBytes(CreateDotNetToolSettings(["appsurface"]))
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: true,
                        ToolCommandName: "appsurface")
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("tools/net9.0/any/DotnetToolSettings.xml", error.Message, StringComparison.Ordinal);
        Assert.Contains("wrong-command", error.Message, StringComparison.Ordinal);
        Assert.Contains("expected command 'appsurface'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenToolSettingsFileDeclaresExtraCommand()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            packageTypes: ["DotnetTool"],
            toolCommandNames: ["appsurface", "extra-command"]);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: true,
                        ToolCommandName: "appsurface")
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("extra-command", error.Message, StringComparison.Ordinal);
        Assert.Contains("only expected command 'appsurface'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenToolSettingsAreMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            packageTypes: ["DotnetTool"]);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: true,
                        ToolCommandName: "appsurface")
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("DotnetToolSettings.xml", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenToolSettingsXmlIsInvalid()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            packageTypes: ["DotnetTool"],
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/DotnetToolSettings.xml"] = Encoding.UTF8.GetBytes("<DotNetCliTool>")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: true,
                        ToolCommandName: "appsurface")
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("invalid DotnetToolSettings.xml", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenToolSettingsCommandNameIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            packageTypes: ["DotnetTool"],
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/DotnetToolSettings.xml"] = Encoding.UTF8.GetBytes(
                    """
                    <DotNetCliTool Version="1">
                      <Commands>
                        <Command EntryPoint="Tool.dll" Runner="dotnet" />
                      </Commands>
                    </DotNetCliTool>
                    """)
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: true,
                        ToolCommandName: "appsurface")
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("missing the Name attribute", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishPlanResolver_ThrowsWhenExpectedDependencyPackageIdIsUnknown()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Install this first.
                includes: Base web hosting.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
                expected_dependency_package_ids:
                  - ForgeTrust.AppSurface.Missing
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web")
        });

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None));

        Assert.Contains("unknown dependency package id 'ForgeTrust.AppSurface.Missing'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishPlanResolver_ValidatesHeldPublicPackageDependenciesWithoutPublishingThem()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: do_not_publish
                publish_reason: Held for provider conformance.
                order: 10
                use_when: Evaluate the source-only contract preview.
                includes: Passive contracts.
                does_not_include: A published package.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
                expected_dependency_package_ids:
                  - ForgeTrust.AppSurface.Expected
              - project: Actual/ForgeTrust.AppSurface.Actual/ForgeTrust.AppSurface.Actual.csproj
                product_family: appsurface
                classification: excluded
                publish_decision: do_not_publish
                publish_reason: Actual test dependency only.
                order: 20
                use_when: Never install directly.
                includes: Actual test dependency.
                does_not_include: A public package.
                start_here_path: Actual/ForgeTrust.AppSurface.Actual/README.md
                note: Test-only excluded dependency.
              - project: Expected/ForgeTrust.AppSurface.Expected/ForgeTrust.AppSurface.Expected.csproj
                product_family: appsurface
                classification: excluded
                publish_decision: do_not_publish
                publish_reason: Expected test dependency only.
                order: 30
                use_when: Never install directly.
                includes: Expected test dependency.
                does_not_include: A public package.
                start_here_path: Expected/ForgeTrust.AppSurface.Expected/README.md
                note: Test-only excluded dependency.
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Actual/ForgeTrust.AppSurface.Actual/ForgeTrust.AppSurface.Actual.csproj", "<Project />");
        await WriteFileAsync("Actual/ForgeTrust.AppSurface.Actual/README.md", "# Actual");
        await WriteFileAsync("Expected/ForgeTrust.AppSurface.Expected/ForgeTrust.AppSurface.Expected.csproj", "<Project />");
        await WriteFileAsync("Expected/ForgeTrust.AppSurface.Expected/README.md", "# Expected");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web",
                ["Actual/ForgeTrust.AppSurface.Actual/ForgeTrust.AppSurface.Actual.csproj"]),
            ["Actual/ForgeTrust.AppSurface.Actual/ForgeTrust.AppSurface.Actual.csproj"] = CreateMetadata(
                "Actual/ForgeTrust.AppSurface.Actual/ForgeTrust.AppSurface.Actual.csproj",
                "ForgeTrust.AppSurface.Actual"),
            ["Expected/ForgeTrust.AppSurface.Expected/ForgeTrust.AppSurface.Expected.csproj"] = CreateMetadata(
                "Expected/ForgeTrust.AppSurface.Expected/ForgeTrust.AppSurface.Expected.csproj",
                "ForgeTrust.AppSurface.Expected")
        });

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None));

        Assert.Contains("expected dependency package ids [ForgeTrust.AppSurface.Expected]", error.Message, StringComparison.Ordinal);
        Assert.Contains("project references resolve to [ForgeTrust.AppSurface.Actual]", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishPlanResolver_ThrowsWhenToolDefinesExpectedPackageDependencies()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Install this first.
                includes: Base web hosting.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj
                product_family: razorwire
                classification: public
                publish_decision: publish
                order: 20
                use_when: Install as a tool.
                includes: CLI command.
                does_not_include: Runtime package.
                start_here_path: Web/ForgeTrust.RazorWire.Cli/README.md
                tool_command_name: razorwire
                expected_dependency_package_ids:
                  - ForgeTrust.AppSurface.Web
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.RazorWire.Cli/README.md", "# CLI");
        var resolver = CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web"),
            ["Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj"] = CreateMetadata(
                "Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj",
                "ForgeTrust.RazorWire.Cli",
                projectReferences: [CombineSafeChildPath(_repositoryRoot, "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj")],
                isTool: true)
        });

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => resolver.ResolveAsync(_repositoryRoot, ManifestPath, CancellationToken.None));

        Assert.Contains("Tool manifest entry", error.Message, StringComparison.Ordinal);
        Assert.Contains("must not define expected package dependencies", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_AcceptsValidPackagesAndRendersReport()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var plan = CreatePlan();
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            dependencies: EmptyDependencies);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            PackageVersion,
            dependencies: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ForgeTrust.AppSurface.Core"] = $"[{PackageVersion}, )"
            });

        var report = new PackageArtifactValidator().Validate(plan, artifactDirectory, PackageVersion);
        var markdown = PackageArtifactReportRenderer.RenderMarkdown(report);

        Assert.Equal(2, report.Entries.Count);
        Assert.Contains("ForgeTrust.AppSurface.Web", markdown, StringComparison.Ordinal);
        Assert.Contains("ForgeTrust.AppSurface.Core", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenArtifactDirectoryIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "missing-artifacts");

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(CreatePlan(), artifactDirectory, PackageVersion));

        Assert.Contains("does not exist", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenExpectedPackageIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(CreatePlan(), artifactDirectory, PackageVersion));

        Assert.Contains("Missing package artifact for 'ForgeTrust.AppSurface.Web'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenUnexpectedPackageExists()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            PackageVersion,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ForgeTrust.AppSurface.Core"] = PackageVersion
            });
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Extra",
            PackageVersion,
            EmptyDependencies);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(CreatePlan(), artifactDirectory, PackageVersion));

        Assert.Contains("Unexpected package artifact 'ForgeTrust.AppSurface.Extra'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenPackageVersionDoesNotMatch()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            "0.0.0-ci.41",
            dependencies: EmptyDependencies);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("expected '0.0.0-ci.42'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenRequiredMetadataIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            dependencies: EmptyDependencies,
            includeReadme: false);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("readme", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenDeclaredReadmeEntryIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            dependencies: EmptyDependencies,
            includeReadmeEntry: false);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("missing required README", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("README.md", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenDefaultDescriptionRemains()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies,
            description: "Package Description");

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("default NuGet package description", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenProjectUrlIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies,
            projectUrl: string.Empty);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("project url", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenProjectUrlDoesNotPointToAppSurfaceWebsite()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies,
            projectUrl: "https://github.com/forge-trust/AppSurface");

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains(RequiredPackageProjectUrl, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_AcceptsProjectUrlWithTrailingSlash()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies,
            projectUrl: $"{RequiredPackageProjectUrl}/");

        var report = new PackageArtifactValidator().Validate(
            new PackagePublishPlan([
                new PackagePublishPlanEntry(
                    "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                    "ForgeTrust.AppSurface.Core",
                    PackagePublishDecision.Publish,
                    [],
                    IsTool: false)
            ]),
            artifactDirectory,
            PackageVersion);

        Assert.Single(report.Entries);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenToolPackageTypeIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.RazorWire.Cli",
            PackageVersion,
            EmptyDependencies);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj",
                        "ForgeTrust.RazorWire.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: true,
                        ToolCommandName: "razorwire")
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("DotnetTool", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenNonToolPackageDeclaresToolPackageType()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            PackageVersion,
            EmptyDependencies,
            packageTypes: ["DotnetTool"]);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                        "ForgeTrust.AppSurface.Web",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("DotnetTool", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenExpectedDependencyIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            PackageVersion,
            dependencies: EmptyDependencies);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                        "ForgeTrust.AppSurface.Web",
                        PackagePublishDecision.Publish,
                        ["ForgeTrust.AppSurface.Core"],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("missing dependency 'ForgeTrust.AppSurface.Core'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenUnexpectedFirstPartyDependencyIsPresent()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.RazorWire.Cli",
            PackageVersion,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ForgeTrust.AppSurface.Core"] = PackageVersion
            },
            packageTypes: ["DotnetTool"],
            toolCommandNames: ["razorwire"]);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false),
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj",
                        "ForgeTrust.RazorWire.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: true,
                        ToolCommandName: "razorwire")
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("unexpected first-party dependencies", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ForgeTrust.AppSurface.Core", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenExpectedDependencyVersionDoesNotMatch()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            PackageVersion,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ForgeTrust.AppSurface.Core"] = "[0.0.0-ci.41, )"
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                        "ForgeTrust.AppSurface.Web",
                        PackagePublishDecision.Publish,
                        ["ForgeTrust.AppSurface.Core"],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("expected same-version dependency", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenAnyDependencyGroupVersionDoesNotMatch()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web",
            PackageVersion,
            dependencies: EmptyDependencies,
            dependencyXml: $$"""
                <dependencies>
                  <group targetFramework="net10.0">
                    <dependency id="ForgeTrust.AppSurface.Core" version="[{{PackageVersion}}, )" />
                  </group>
                  <group targetFramework="net9.0">
                    <dependency id="ForgeTrust.AppSurface.Core" version="0.0.0-ci.41" />
                  </group>
                </dependencies>
            """);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                        "ForgeTrust.AppSurface.Web",
                        PackagePublishDecision.Publish,
                        ["ForgeTrust.AppSurface.Core"],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("expected same-version dependency", error.Message, StringComparison.Ordinal);
        Assert.Contains("0.0.0-ci.41", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenFirstPartyAssemblyVersionDoesNotMatch()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            dependencies: EmptyDependencies,
            assemblyEntries: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["lib/net10.0/ForgeTrust.AppSurface.Core.dll"] = typeof(PackageArtifactValidationTests).Assembly.Location
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("informational version", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ForgeTrust.AppSurface.Core.dll", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_SkipsReferenceAssemblyPayloadVersionChecks()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            dependencies: EmptyDependencies,
            assemblyEntries: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ref/net10.0/ForgeTrust.AppSurface.Core.dll"] = typeof(PackageArtifactValidationTests).Assembly.Location
            });

        var report = new PackageArtifactValidator().Validate(
            new PackagePublishPlan([
                new PackagePublishPlanEntry(
                    "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                    "ForgeTrust.AppSurface.Core",
                    PackagePublishDecision.Publish,
                    [],
                    IsTool: false)
            ]),
            artifactDirectory,
            PackageVersion);

        Assert.Single(report.Entries);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenDuplicatePackageArtifactsExist()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            "0.0.0-ci.43",
            EmptyDependencies);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("multiple artifacts", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenNuspecIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies,
            includeNuspec: false);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains(".nuspec", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenMultipleNuspecFilesExist()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["extra.nuspec"] = Encoding.UTF8.GetBytes("<package />")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("multiple .nuspec", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsPackageIndexExceptionWhenNuspecXmlIsInvalid()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies,
            includeNuspec: false,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["ForgeTrust.AppSurface.Core.nuspec"] = Encoding.UTF8.GetBytes("<package><metadata></package>")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("invalid nuspec XML", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(error.InnerException);
    }

    [Theory]
    [InlineData(false, true, "id")]
    [InlineData(true, false, "version")]
    public void PackageArtifactValidator_ThrowsWhenPackageIdentityMetadataIsMissing(
        bool includeId,
        bool includeVersion,
        string metadataName)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies,
            includeId: includeId,
            includeVersion: includeVersion);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains($"metadata '{metadataName}'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenFirstPartyAssemblyIsNotValidPortableExecutable()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Core",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["lib/net10.0/ForgeTrust.AppSurface.Core.dll"] = Encoding.UTF8.GetBytes("not a portable executable")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        "ForgeTrust.AppSurface.Core",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("could not be inspected", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenTailwindRuntimePayloadIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind.Runtime.linux-x64",
            PackageVersion,
            EmptyDependencies);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web.Tailwind/runtimes/ForgeTrust.AppSurface.Web.Tailwind.Runtime.linux-x64.csproj",
                        "ForgeTrust.AppSurface.Web.Tailwind.Runtime.linux-x64",
                        PackagePublishDecision.SupportPublish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("missing required payload", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("runtimes/linux-x64/native/tailwindcss-linux-x64", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenTailwindRuntimeIdIsUnsupported()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind.Runtime.solaris-x64",
            PackageVersion,
            EmptyDependencies);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web.Tailwind/runtimes/ForgeTrust.AppSurface.Web.Tailwind.Runtime.solaris-x64.csproj",
                        "ForgeTrust.AppSurface.Web.Tailwind.Runtime.solaris-x64",
                        PackagePublishDecision.SupportPublish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("unsupported runtime id", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("solaris-x64", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_AcceptsTailwindRuntimePayload()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind.Runtime.linux-x64",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["runtimes/linux-x64/native/tailwindcss-linux-x64"] = Encoding.UTF8.GetBytes("tailwind binary")
            });

        var report = new PackageArtifactValidator().Validate(
            new PackagePublishPlan([
                new PackagePublishPlanEntry(
                    "Web/ForgeTrust.AppSurface.Web.Tailwind/runtimes/ForgeTrust.AppSurface.Web.Tailwind.Runtime.linux-x64.csproj",
                    "ForgeTrust.AppSurface.Web.Tailwind.Runtime.linux-x64",
                    PackagePublishDecision.SupportPublish,
                    [],
                    IsTool: false)
            ]),
            artifactDirectory,
            PackageVersion);

        Assert.Single(report.Entries);
    }

    [Fact]
    public void PackageArtifactValidator_AcceptsTailwindMainPackageHostScopedContract()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind",
            PackageVersion,
            EmptyDependencies,
            rawEntries: TailwindMainPackageEntries());

        var report = new PackageArtifactValidator().Validate(
            new PackagePublishPlan([
                new PackagePublishPlanEntry(
                    "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
                    "ForgeTrust.AppSurface.Web.Tailwind",
                    PackagePublishDecision.Publish,
                    [],
                    IsTool: false)
            ]),
            artifactDirectory,
            PackageVersion);

        Assert.Single(report.Entries);
    }

    [Fact]
    public void PackageArtifactValidator_ReadPackageEntryBytesThrowsWhenRequiredArchiveEntryIsMissing()
    {
        var packagePath = CombineSafeChildPath(_repositoryRoot, "artifacts/missing-entry.nupkg");
        Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            archive.CreateEntry("present.txt");
        }

        var error = Assert.Throws<PackageIndexException>(
            () => PackageArtifactValidator.ReadPackageEntryBytes(
                packagePath,
                "build/tailwind.release.json",
                "ForgeTrust.AppSurface.Web.Tailwind"));

        Assert.Contains(
            "Package 'ForgeTrust.AppSurface.Web.Tailwind' is missing required entry 'build/tailwind.release.json'.",
            error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ReadPackageEntryBytesRejectsOversizedRequiredArchiveEntry()
    {
        var packagePath = CombineSafeChildPath(_repositoryRoot, "artifacts/oversized-entry.nupkg");
        Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("build/tailwind.release.json", CompressionLevel.SmallestSize);
            using var stream = entry.Open();
            stream.Write(new byte[(1024 * 1024) + 1]);
        }

        var error = Assert.Throws<PackageIndexException>(
            () => PackageArtifactValidator.ReadPackageEntryBytes(
                packagePath,
                "build/tailwind.release.json",
                "ForgeTrust.AppSurface.Web.Tailwind"));

        Assert.Contains("exceeds the 1048576-byte validation limit", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ReadPackageEntryBytesAcceptsRequiredArchiveEntryAtTheSizeLimit()
    {
        var packagePath = CombineSafeChildPath(_repositoryRoot, "artifacts/at-size-limit-entry.nupkg");
        Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("build/tailwind.release.json", CompressionLevel.SmallestSize);
            using var stream = entry.Open();
            stream.Write(new byte[1024 * 1024]);
        }

        var bytes = PackageArtifactValidator.ReadPackageEntryBytes(
            packagePath,
            "build/tailwind.release.json",
            "ForgeTrust.AppSurface.Web.Tailwind");

        Assert.Equal(1024 * 1024, bytes.Length);
    }

    [Fact]
    public void PackageArtifactValidator_ReadBoundedPackageEntryRejectsOversizedStream()
    {
        // Exercise the byte limit without relying on how the runtime handles inconsistent ZIP lengths.
        using var stream = new MemoryStream(new byte[(1024 * 1024) + 1]);

        var error = Assert.Throws<PackageIndexException>(
            () => PackageArtifactValidator.ReadBoundedPackageEntry(
                stream,
                "build/tailwind.release.json",
                "ForgeTrust.AppSurface.Web.Tailwind"));

        Assert.Contains("exceeds the 1048576-byte validation limit", error.Message, StringComparison.Ordinal);
    }

    // Before .NET 10.0.16 the runtime streams an entry past its declared size; from 10.0.16 it stops there.
    // The two paths may report different reasons, but every case must be refused on every runtime.
    [Theory]
    [InlineData(CompressionLevel.NoCompression, (1024 * 1024) + 1, 0u)]
    [InlineData(CompressionLevel.NoCompression, (1024 * 1024) + 1, 1024u * 1024)]
    [InlineData(CompressionLevel.NoCompression, 1025, 0u)]
    [InlineData(CompressionLevel.NoCompression, 4096, 4095u)]
    [InlineData(CompressionLevel.SmallestSize, 4096, 1024u)]
    [InlineData(CompressionLevel.SmallestSize, 4096, 4097u)]
    public void PackageArtifactValidator_ReadPackageEntryBytesRejectsDeclaredSizeThatDiffersFromTheArchivedData(
        CompressionLevel compressionLevel, int archivedBytes, uint declaredBytes)
    {
        var packagePath = WriteEntryWithPatchedCentralDirectory(
            "artifacts/wrong-size-entry.nupkg", compressionLevel, archivedBytes, fieldOffset: 24, declaredBytes);

        Assert.Throws<PackageIndexException>(
            () => PackageArtifactValidator.ReadPackageEntryBytes(
                packagePath,
                "build/tailwind.release.json",
                "ForgeTrust.AppSurface.Web.Tailwind"));
    }

    [Fact]
    public void PackageArtifactValidator_ReadPackageEntryBytesRejectsChecksumMismatch()
    {
        var packagePath = WriteEntryWithPatchedCentralDirectory(
            "artifacts/wrong-checksum-entry.nupkg", CompressionLevel.NoCompression, 4096, fieldOffset: 16, 1u);

        Assert.Throws<PackageIndexException>(
            () => PackageArtifactValidator.ReadPackageEntryBytes(
                packagePath,
                "build/tailwind.release.json",
                "ForgeTrust.AppSurface.Web.Tailwind"));
    }

    [Fact]
    public void PackageArtifactValidator_ReadPackageEntryBytesReportsUndecodableEntry()
    {
        var packagePath = WriteEntryWithPatchedCentralDirectory(
            "artifacts/undecodable-entry.nupkg", CompressionLevel.SmallestSize, 4096, fieldOffset: 24, 4096u);
        var archiveBytes = File.ReadAllBytes(packagePath);
        var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(archiveBytes.AsSpan(26));
        var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(archiveBytes.AsSpan(28));
        // Block type 3 is reserved, so no Deflate decoder accepts it.
        archiveBytes[30 + nameLength + extraLength] = 0x07;
        File.WriteAllBytes(packagePath, archiveBytes);

        var error = Assert.Throws<PackageIndexException>(
            () => PackageArtifactValidator.ReadPackageEntryBytes(
                packagePath,
                "build/tailwind.release.json",
                "ForgeTrust.AppSurface.Web.Tailwind"));

        Assert.Contains("could not be decoded", error.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidDataException>(error.InnerException);
    }

    [Fact]
    public void PackageArtifactValidator_ReadPackageEntryBytesAcceptsDeflateEntryExpandedByFlushing()
    {
        var packagePath = CombineSafeChildPath(_repositoryRoot, "artifacts/flushed-entry.nupkg");
        Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
        var content = Enumerable.Range(0, 256).Select(static value => (byte)value).ToArray();
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("build/tailwind.release.json", CompressionLevel.SmallestSize);
            using var stream = entry.Open();
            foreach (var value in content)
            {
                stream.WriteByte(value);
                stream.Flush();
            }
        }

        using (var archive = ZipFile.OpenRead(packagePath))
        {
            var entry = archive.GetEntry("build/tailwind.release.json")!;
            Assert.True(entry.CompressedLength > entry.Length * 5, "Flushing must expand the entry for this case.");
        }

        var bytes = PackageArtifactValidator.ReadPackageEntryBytes(
            packagePath,
            "build/tailwind.release.json",
            "ForgeTrust.AppSurface.Web.Tailwind");

        Assert.Equal(content, bytes);
    }

    [Theory]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.SmallestSize)]
    public void PackageArtifactValidator_ReadPackageEntryBytesAcceptsIncompressibleEntryAtTheSizeLimit(
        CompressionLevel compressionLevel)
    {
        var packagePath = CombineSafeChildPath(_repositoryRoot, "artifacts/incompressible-entry.nupkg");
        Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
        var content = new byte[1024 * 1024];
        new Random(20261211).NextBytes(content);
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("build/tailwind.release.json", compressionLevel);
            using var stream = entry.Open();
            stream.Write(content);
        }

        using (var archive = ZipFile.OpenRead(packagePath))
        {
            var entry = archive.GetEntry("build/tailwind.release.json")!;
            Assert.True(
                compressionLevel == CompressionLevel.NoCompression || entry.CompressedLength >= entry.Length,
                "Random data must not shrink, so this case exercises deflate framing overhead.");
        }

        var bytes = PackageArtifactValidator.ReadPackageEntryBytes(
            packagePath,
            "build/tailwind.release.json",
            "ForgeTrust.AppSurface.Web.Tailwind");

        Assert.Equal(content, bytes);
    }

    private string WriteEntryWithPatchedCentralDirectory(
        string relativePath, CompressionLevel compressionLevel, int archivedBytes, int fieldOffset, uint value)
    {
        var packagePath = CombineSafeChildPath(_repositoryRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("build/tailwind.release.json", compressionLevel);
            using var stream = entry.Open();
            stream.Write(new byte[archivedBytes]);
        }

        var archiveBytes = File.ReadAllBytes(packagePath);
        var centralDirectoryOffset = archiveBytes.AsSpan().IndexOf("PK\u0001\u0002"u8);
        Assert.True(centralDirectoryOffset >= 0, "The test package must contain a central-directory entry.");
        BinaryPrimitives.WriteUInt32LittleEndian(archiveBytes.AsSpan(centralDirectoryOffset + fieldOffset), value);
        File.WriteAllBytes(packagePath, archiveBytes);
        return packagePath;
    }

    [Theory]
    [InlineData("build/tailwind.release.json")]
    [InlineData("build/tailwind.version")]
    [InlineData("build/ForgeTrust.AppSurface.Web.Tailwind.targets")]
    public void PackageArtifactValidator_ThrowsWhenTailwindMainPackageHostScopedAssetIsMissing(string missingEntry)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var entries = TailwindMainPackageEntries();
        entries.Remove(missingEntry);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind",
            PackageVersion,
            EmptyDependencies,
            rawEntries: entries);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
                        "ForgeTrust.AppSurface.Web.Tailwind",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains($"missing required host-scoped Tailwind asset '{missingEntry}'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenTailwindMainPackageContainsRuntimePayload()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var entries = TailwindMainPackageEntries();
        entries["runtimes/linux-x64/native/tailwindcss-linux-x64"] = Encoding.UTF8.GetBytes("tailwind binary");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind",
            PackageVersion,
            EmptyDependencies,
            rawEntries: entries);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
                        "ForgeTrust.AppSurface.Web.Tailwind",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("must not contain a native Tailwind runtime payload", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenTailwindMainPackageDependsOnRuntimeCompanion()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind",
            PackageVersion,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ForgeTrust.AppSurface.Web.Tailwind.Runtime.linux-x64"] = $"[{PackageVersion}]"
            },
            rawEntries: TailwindMainPackageEntries());

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
                        "ForgeTrust.AppSurface.Web.Tailwind",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("must not depend on Tailwind runtime companion packages", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("null")]
    [InlineData("{}")]
    public void PackageArtifactValidator_RejectsNonStringTailwindManifestVersion(string versionJson)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var entries = TailwindMainPackageEntries();
        entries["build/tailwind.release.json"] = Encoding.UTF8.GetBytes($"{{\"version\":{versionJson}}}");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind",
            PackageVersion,
            EmptyDependencies,
            rawEntries: entries);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
                        "ForgeTrust.AppSurface.Web.Tailwind",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("version property must be a JSON string", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[]", "manifest root must be a JSON object")]
    [InlineData("\"4.1.0\"", "manifest root must be a JSON object")]
    [InlineData("{\"version\":\"\"}", "version property must not be empty or whitespace")]
    [InlineData("{\"version\":\"   \"}", "version property must not be empty or whitespace")]
    public void PackageArtifactValidator_RejectsMalformedTailwindManifestShape(string manifestJson, string expectedFailure)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var entries = TailwindMainPackageEntries();
        entries["build/tailwind.release.json"] = Encoding.UTF8.GetBytes(manifestJson);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind",
            PackageVersion,
            EmptyDependencies,
            rawEntries: entries);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
                        "ForgeTrust.AppSurface.Web.Tailwind",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains(expectedFailure, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_RejectsTailwindManifestThatViolatesRuntimeContract()
    {
        var cases = new (string Manifest, string ExpectedFailure)[]
        {
            ("{\"version\":\"4.1.0\",\"baseUrl\":\"https://example.test/release\",\"assets\":[]}", "schemaVersion property must be a JSON integer"),
            (TailwindManifestJson(schemaVersion: "2"), "Unsupported Tailwind release manifest schema '2'"),
            (TailwindManifestJson(schemaVersion: "\"1\""), "schemaVersion property must be a JSON integer"),
            (TailwindManifestJson(version: "\"4.1\""), "version is not canonical stable major.minor.patch"),
            (TailwindManifestJson(version: "\"04.1.0\""), "version is not canonical stable major.minor.patch"),
            (TailwindManifestJson(version: "\"4..0\""), "version is not canonical stable major.minor.patch"),
            (TailwindManifestJson(version: "\"1234567890.1.0\""), "version is not canonical stable major.minor.patch"),
            (TailwindManifestJson(version: "\"4.x.0\""), "version is not canonical stable major.minor.patch"),
            (TailwindManifestJson(baseUrl: "\"http://example.test/release\""), "baseUrl must be an absolute HTTPS URL"),
            (TailwindManifestJson(baseUrl: "\"not a URI\""), "baseUrl must be an absolute HTTPS URL"),
            ("{\"schemaVersion\":1,\"version\":\"4.1.0\",\"baseUrl\":\"https://example.test/release\"}", "assets property must be a JSON array"),
            (TailwindManifestJson(assets: "{}"), "assets property must be a JSON array"),
            (TailwindManifestJson(assets: "[null]"), "Every Tailwind release manifest asset must be a JSON object"),
            (TailwindManifestJson(assets: TailwindAssetsJson.Replace("\"rid\"", "\"unsupported\"", StringComparison.Ordinal)), "rid property must be a non-empty JSON string"),
            (TailwindManifestJson(assets: TailwindAssetsJson.Replace("\"linux-x64\"", "\"\"", StringComparison.Ordinal)), "rid property must be a non-empty JSON string"),
            (TailwindManifestJson(assets: TailwindAssetsJson.Replace("\"binaryName\"", "\"unsupported\"", StringComparison.Ordinal)), "binaryName property must be a non-empty JSON string"),
            (TailwindManifestJson(assets: TailwindAssetsJson.Replace("\"sha256\"", "\"unsupported\"", StringComparison.Ordinal)), "sha256 property must be a non-empty JSON string"),
            (TailwindManifestJson(assets: TailwindAssetsJson.Replace("\"linux-x64\"", "\"linux-arm\"", StringComparison.Ordinal)), "unsupported or duplicate asset RID"),
            (TailwindManifestJson(assets: TailwindAssetsJson.Replace("\"linux-arm64\"", "\"linux-x64\"", StringComparison.Ordinal)), "unsupported or duplicate asset RID"),
            (TailwindManifestJson(assets: TailwindAssetsJson.Replace("tailwindcss-linux-x64", "tailwindcss-linux-arm64", StringComparison.Ordinal)), "asset 'linux-x64' is invalid"),
            (TailwindManifestJson(assets: TailwindAssetsJson.Replace(new string('a', 64), new string('A', 64), StringComparison.Ordinal)), "asset 'linux-x64' is invalid"),
            (TailwindManifestJson(assets: TailwindAssetsJson.Replace(new string('a', 64), new string('a', 63), StringComparison.Ordinal)), "asset 'linux-x64' is invalid"),
            (TailwindManifestJson(assets: "[]"), "must contain exactly the five supported Tailwind assets")
        };

        for (var index = 0; index < cases.Length; index++)
        {
            var artifactDirectory = CombineSafeChildPath(_repositoryRoot, $"artifacts-{index}");
            Directory.CreateDirectory(artifactDirectory);
            var entries = TailwindMainPackageEntries();
            entries["build/tailwind.release.json"] = Encoding.UTF8.GetBytes(cases[index].Manifest);
            WritePackage(
                artifactDirectory,
                "ForgeTrust.AppSurface.Web.Tailwind",
                PackageVersion,
                EmptyDependencies,
                rawEntries: entries);

            var error = Assert.Throws<PackageIndexException>(
                () => new PackageArtifactValidator().Validate(
                    new PackagePublishPlan([
                        new PackagePublishPlanEntry(
                            "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
                            "ForgeTrust.AppSurface.Web.Tailwind",
                            PackagePublishDecision.Publish,
                            [],
                            IsTool: false)
                    ]),
                    artifactDirectory,
                    PackageVersion));

            Assert.Contains(cases[index].ExpectedFailure, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenTailwindVersionDisagreesWithManifestVersion()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var entries = TailwindMainPackageEntries();
        entries["build/tailwind.version"] = Encoding.UTF8.GetBytes("4.2.0");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind",
            PackageVersion,
            EmptyDependencies,
            rawEntries: entries);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
                        "ForgeTrust.AppSurface.Web.Tailwind",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains(
            "Package 'ForgeTrust.AppSurface.Web.Tailwind' has inconsistent Tailwind version metadata: build/tailwind.release.json is '4.1.0', while build/tailwind.version is '4.2.0'.",
            error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenRepositoryRootProvidedButCheckedInSourceTailwindManifestIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind",
            PackageVersion,
            EmptyDependencies,
            rawEntries: TailwindMainPackageEntries());

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
                        "ForgeTrust.AppSurface.Web.Tailwind",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion,
                repositoryRoot: _repositoryRoot));

        var expectedRelativePath = Path.Join("Web", "ForgeTrust.AppSurface.Web.Tailwind", "tailwind.release.json");
        Assert.Contains(
            $"Package 'ForgeTrust.AppSurface.Web.Tailwind' requires source manifest '{expectedRelativePath}' for byte-identity validation.",
            error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenPackedTailwindManifestBytesDifferFromSourceManifestDespiteSameSemanticContent()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind",
            PackageVersion,
            EmptyDependencies,
            rawEntries: TailwindMainPackageEntries());

        var sourceManifestPath = CombineSafeChildPath(
            _repositoryRoot,
            "Web/ForgeTrust.AppSurface.Web.Tailwind/tailwind.release.json");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceManifestPath)!);
        File.WriteAllText(sourceManifestPath, "{\n  \"version\": \"4.1.0\"\n}\n", Encoding.UTF8);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
                        "ForgeTrust.AppSurface.Web.Tailwind",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion,
                repositoryRoot: _repositoryRoot));

        Assert.Contains(
            "Package 'ForgeTrust.AppSurface.Web.Tailwind' build/tailwind.release.json does not byte-match the checked-in source manifest.",
            error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_AcceptsTailwindMainPackageWhenSourceManifestByteMatches()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Web.Tailwind",
            PackageVersion,
            EmptyDependencies,
            rawEntries: TailwindMainPackageEntries());

        var sourceManifestPath = CombineSafeChildPath(
            _repositoryRoot,
            "Web/ForgeTrust.AppSurface.Web.Tailwind/tailwind.release.json");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceManifestPath)!);
        File.WriteAllBytes(sourceManifestPath, TailwindMainPackageEntries()["build/tailwind.release.json"]);

        var report = new PackageArtifactValidator().Validate(
            new PackagePublishPlan([
                new PackagePublishPlanEntry(
                    "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
                    "ForgeTrust.AppSurface.Web.Tailwind",
                    PackagePublishDecision.Publish,
                    [],
                    IsTool: false)
            ]),
            artifactDirectory,
            PackageVersion,
            repositoryRoot: _repositoryRoot);

        Assert.Single(report.Entries);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenSuspiciousPayloadIsUnclassified()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                new PackagePayloadInventory()));

        Assert.Contains("ASPKG123", error.Message, StringComparison.Ordinal);
        Assert.Contains("tools/net10.0/any/reportgenerator/ReportGenerator.dll", error.Message, StringComparison.Ordinal);
        Assert.Contains("Problem:", error.Message, StringComparison.Ordinal);
        Assert.Contains("Fix:", error.Message, StringComparison.Ordinal);
        Assert.Contains("packages/README.md#redistributed-payloads", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("runtimes/linux-x64/native/copied-tool", "runtimes/*/native/**")]
    [InlineData("tools/net10.0/any/copied-tool.exe", "*.exe")]
    [InlineData("content/app/app.min.js", "*.min.js")]
    public void PackageArtifactValidator_ClassifiesSuspiciousPayloadRules(string entryPath, string expectedRule)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [entryPath] = Encoding.UTF8.GetBytes("suspicious payload")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                new PackagePayloadInventory()));

        Assert.Contains("ASPKG123", error.Message, StringComparison.Ordinal);
        Assert.Contains(expectedRule, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenThirdPartyLookingAssemblyIsUnclassified()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["lib/net10.0/Newtonsoft.Json.dll"] = Encoding.UTF8.GetBytes("third-party assembly")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                new PackagePayloadInventory()));

        Assert.Contains("ASPKG123", error.Message, StringComparison.Ordinal);
        Assert.Contains("lib/net10.0/Newtonsoft.Json.dll", error.Message, StringComparison.Ordinal);
        Assert.Contains("*.dll", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_AcceptsForgeTrustAssemblyAsFirstPartyPayload()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Flow",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["analyzers/dotnet/cs/ForgeTrust.AppSurface.Flow.Generators.dll"] = Encoding.UTF8.GetBytes("first-party analyzer")
            });

        var report = new PackageArtifactValidator().Validate(
            new PackagePublishPlan([
                new PackagePublishPlanEntry(
                    "Flow/ForgeTrust.AppSurface.Flow/ForgeTrust.AppSurface.Flow.csproj",
                    "ForgeTrust.AppSurface.Flow",
                    PackagePublishDecision.Publish,
                    [],
                    IsTool: false)
            ]),
            artifactDirectory,
            PackageVersion,
            _repositoryRoot,
            new PackagePayloadInventory());

        Assert.Single(report.Entries);
    }

    [Fact]
    public void PackageArtifactValidator_AcceptsWildcardSegmentPayloadPattern()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["lib/net10.0/Newtonsoft.Json.dll"] = Encoding.UTF8.GetBytes("third-party assembly"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("Newtonsoft.Json 13.0.3 MIT")
            });
        var inventory = new PackagePayloadInventory
        {
            Notices =
            {
                new PackagePayloadNoticeRecord
                {
                    Id = "json-assembly",
                    PackageId = "ForgeTrust.AppSurface.Cli",
                    Component = "Newtonsoft.Json",
                    Version = "13.0.3",
                    License = "MIT",
                    SourceUrl = "https://www.newtonsoft.com/json",
                    PayloadPatterns = { "lib/net10.0/*.dll" },
                    NoticePaths = { "THIRD-PARTY-NOTICES.md" },
                    Markers = { "Newtonsoft.Json", "13.0.3", "MIT" }
                }
            }
        };

        var report = new PackageArtifactValidator().Validate(
            new PackagePublishPlan([
                new PackagePublishPlanEntry(
                    "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                    "ForgeTrust.AppSurface.Cli",
                    PackagePublishDecision.Publish,
                    [],
                    IsTool: false)
            ]),
            artifactDirectory,
            PackageVersion,
            _repositoryRoot,
            inventory);

        var payloadResult = Assert.Single(Assert.Single(report.Entries).PayloadResults!);
        Assert.Equal(["lib/net10.0/Newtonsoft.Json.dll"], payloadResult.PayloadEntries);
    }

    [Fact]
    public void PackageArtifactValidator_AcceptsTrailingWildcardSegmentPayloadPattern()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["lib/net10.0/Newtonsoft.Json.dll"] = Encoding.UTF8.GetBytes("third-party assembly"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("Newtonsoft.Json 13.0.3 MIT")
            });
        var inventory = new PackagePayloadInventory
        {
            Notices =
            {
                new PackagePayloadNoticeRecord
                {
                    Id = "json-assembly",
                    PackageId = "ForgeTrust.AppSurface.Cli",
                    Component = "Newtonsoft.Json",
                    Version = "13.0.3",
                    License = "MIT",
                    SourceUrl = "https://www.newtonsoft.com/json",
                    PayloadPatterns = { "lib/net10.0/Newtonsoft*" },
                    NoticePaths = { "THIRD-PARTY-NOTICES.md" },
                    Markers = { "Newtonsoft.Json", "13.0.3", "MIT" }
                }
            }
        };

        var report = new PackageArtifactValidator().Validate(
            CreateCliPublishPlan(),
            artifactDirectory,
            PackageVersion,
            _repositoryRoot,
            inventory);

        var payloadResult = Assert.Single(Assert.Single(report.Entries).PayloadResults!);
        Assert.Equal(["lib/net10.0/Newtonsoft.Json.dll"], payloadResult.PayloadEntries);
    }

    [Fact]
    public void PackageArtifactValidator_AcceptsNoticeClassifiedPayloadAndReportsCoverage()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["tools/net10.0/any/reportgenerator/ReportGenerator.resources.dll"] = Encoding.UTF8.GetBytes("copied satellite"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });

        var report = new PackageArtifactValidator().Validate(
            new PackagePublishPlan([
                new PackagePublishPlanEntry(
                    "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                    "ForgeTrust.AppSurface.Cli",
                    PackagePublishDecision.Publish,
                    [],
                    IsTool: false)
            ]),
            artifactDirectory,
            PackageVersion,
            _repositoryRoot,
            CreateReportGeneratorInventory());

        var entry = Assert.Single(report.Entries);
        var payloadResult = Assert.Single(entry.PayloadResults!);
        Assert.Equal(2, entry.SuspiciousPayloadCount);
        Assert.Equal(2, entry.CoveredSuspiciousPayloadCount);
        Assert.Equal("cli-reportgenerator-tool-payload", payloadResult.RecordId);
        Assert.Equal("notice_enforced", payloadResult.Status);
        Assert.Equal("Directory.Packages.props", payloadResult.VersionSource);
        Assert.Equal(
            [
                "tools/net10.0/any/reportgenerator/ReportGenerator.dll",
                "tools/net10.0/any/reportgenerator/ReportGenerator.resources.dll"
            ],
            payloadResult.PayloadEntries);
        var markdown = PackageArtifactReportRenderer.RenderMarkdown(report);
        Assert.Contains("Suspicious payloads", markdown, StringComparison.Ordinal);
        Assert.Contains("| `ForgeTrust.AppSurface.Cli` |", markdown, StringComparison.Ordinal);
        Assert.Contains("| 2/2 |", markdown, StringComparison.Ordinal);
        Assert.Contains("## Redistributed payload coverage", markdown, StringComparison.Ordinal);
        Assert.Contains("`cli-reportgenerator-tool-payload`", markdown, StringComparison.Ordinal);
        Assert.Contains("`THIRD-PARTY-NOTICES.md`", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_AllowsRepositoryRootAsEvidencePath()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });
        var inventory = CreateReportGeneratorInventory();
        inventory.Notices[0].SourcePaths.Clear();
        inventory.Notices[0].SourcePaths.Add(".");

        var report = new PackageArtifactValidator().Validate(
            CreateCliPublishPlan(),
            artifactDirectory,
            PackageVersion,
            _repositoryRoot,
            inventory);

        var entry = Assert.Single(report.Entries);
        Assert.Equal(1, entry.CoveredSuspiciousPayloadCount);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenAuditOverlapsNoticeClassifiedPayload()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });
        var inventory = CreateReportGeneratorInventory();
        inventory.Audits.Add(
            new PackagePayloadAuditRecord
            {
                Id = "broad-tool-closure",
                PackageId = "ForgeTrust.AppSurface.Cli",
                AppliesTo = { "tools/net10.0/any/**/*.dll" },
                MatchedRule = "dotnet tool dependency closure",
                EvidenceKind = "dotnet_tool_dependency_closure",
                SourcePaths = { "Directory.Packages.props" },
                Reason = "Broad closure must not cover noticed payloads.",
                ReviewedOn = "2026-06-07",
                Source = "synthetic test",
                RevalidateWhen = "Package layout changes."
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("ASPKG138", error.Message, StringComparison.Ordinal);
        Assert.Contains("broad-tool-closure", error.Message, StringComparison.Ordinal);
        Assert.Contains("tools/net10.0/any/reportgenerator/ReportGenerator.dll", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenNoticeMarkerIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                CreateReportGeneratorInventory()));

        Assert.Contains("ASPKG126", error.Message, StringComparison.Ordinal);
        Assert.Contains("Apache-2.0", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenPayloadPatternUsesEmbeddedGlobstar()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });
        var inventory = CreateReportGeneratorInventory();
        inventory.Notices[0].PayloadPatterns.Add("tools/**reportgenerator/**");

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("ASPKG128", error.Message, StringComparison.Ordinal);
        Assert.Contains("tools/**reportgenerator/**", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenPayloadPatternIsEmpty()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });
        var inventory = CreateReportGeneratorInventory();
        inventory.Notices[0].PayloadPatterns.Clear();
        inventory.Notices[0].PayloadPatterns.Add("");

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("must not be empty", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenInventoryPathEscapesRepository()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });
        var inventory = CreateReportGeneratorInventory();
        inventory.Notices[0].SourcePaths.Add("../outside.txt");

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("ASPKG135", error.Message, StringComparison.Ordinal);
        Assert.Contains("escapes the repository root", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenInventoryPathIsAbsolute()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });
        var inventory = CreateReportGeneratorInventory();
        inventory.Notices[0].SourcePaths.Add(CombineSafeChildPath(_repositoryRoot, "Directory.Packages.props"));

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("ASPKG135", error.Message, StringComparison.Ordinal);
        Assert.Contains("repository-relative", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenPayloadInventoryReferencesUnknownPackage()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies);
        var inventory = new PackagePayloadInventory
        {
            Notices =
            {
                new PackagePayloadNoticeRecord
                {
                    Id = "stale-notice",
                    PackageId = "ForgeTrust.Missing.Package",
                    Component = "Missing component",
                    Version = "1.0.0",
                    License = "MIT",
                    SourceUrl = "https://example.invalid/missing",
                    PayloadPatterns = { "tools/**" },
                    NoticePaths = { "THIRD-PARTY-NOTICES.md" },
                    Markers = { "Missing component" }
                }
            },
            Audits =
            {
                new PackagePayloadAuditRecord
                {
                    Id = "stale-audit",
                    PackageId = "ForgeTrust.Missing.AuditPackage",
                    AppliesTo = { "tools/**" },
                    EvidenceKind = "manual_audit",
                    SourcePaths = { "Directory.Packages.props" },
                    Reason = "Missing audit package.",
                    ReviewedOn = "2026-06-12",
                    Source = "synthetic test",
                    RevalidateWhen = "Package layout changes."
                }
            }
        };

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("ASPKG136", error.Message, StringComparison.Ordinal);
        Assert.Contains("ForgeTrust.Missing.Package", error.Message, StringComparison.Ordinal);
        Assert.Contains("ForgeTrust.Missing.AuditPackage", error.Message, StringComparison.Ordinal);
        Assert.Contains("packages/package-index.yml", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_AllowsGlobstarToMatchZeroSegmentsAndTrailingStar()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/reportgenerator/ReportGenerator"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });
        var inventory = CreateReportGeneratorInventory();
        inventory.Notices[0].PayloadPatterns.Clear();
        inventory.Notices[0].PayloadPatterns.Add("tools/**/reportgenerator/ReportGenerator*");

        var report = new PackageArtifactValidator().Validate(
            CreateCliPublishPlan(),
            artifactDirectory,
            PackageVersion,
            _repositoryRoot,
            inventory);

        var entry = Assert.Single(report.Entries);
        Assert.Equal(1, entry.SuspiciousPayloadCount);
        Assert.Equal(1, entry.CoveredSuspiciousPayloadCount);
        var payloadResult = Assert.Single(entry.PayloadResults!);
        Assert.Equal("tools/reportgenerator/ReportGenerator", Assert.Single(payloadResult.PayloadEntries));
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenInventoryPathUsesWindowsDriveRoot()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });
        var inventory = CreateReportGeneratorInventory();
        inventory.Notices[0].SourcePaths.Add("C:/tmp/Directory.Packages.props");

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("ASPKG135", error.Message, StringComparison.Ordinal);
        Assert.Contains("repository-relative", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenInventoryPathUsesBackslashRoot()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });
        var inventory = CreateReportGeneratorInventory();
        inventory.Notices[0].SourcePaths.Add("\\tmp\\Directory.Packages.props");

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("ASPKG135", error.Message, StringComparison.Ordinal);
        Assert.Contains("repository-relative", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenNoticePathUsesCurrentDirectorySegment()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });
        var inventory = CreateReportGeneratorInventory();
        inventory.Notices[0].NoticePaths.Clear();
        inventory.Notices[0].NoticePaths.Add("./THIRD-PARTY-NOTICES.md");

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("current-directory segments", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenNoticePathIsSlashOnly()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });
        var inventory = CreateReportGeneratorInventory();
        inventory.Notices[0].NoticePaths.Clear();
        inventory.Notices[0].NoticePaths.Add("/");

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("package payload paths must be relative", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenPackageEntriesCollideAfterNormalization()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("one"),
                ["third-party-notices.md"] = Encoding.UTF8.GetBytes("two")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        "ForgeTrust.AppSurface.Cli",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion));

        Assert.Contains("duplicate package entry path", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_AcceptsGeneratedFirstPartyAuditAndReportsCoverage()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Web/ForgeTrust.RazorWire/assets/src/razorwire.ts", "source");
        WriteFile("Web/ForgeTrust.RazorWire/wwwroot/razorwire/razorwire.js", "generated");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.RazorWire",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["content/razorwire/razorwire.js"] = Encoding.UTF8.GetBytes("generated")
            });

        var inventory = new PackagePayloadInventory
        {
            Audits =
            {
                new PackagePayloadAuditRecord
                {
                    Id = "razorwire-generated-browser-assets",
                    PackageId = "ForgeTrust.RazorWire",
                    AppliesTo = { "content/razorwire/razorwire.js" },
                    MatchedRule = "embedded generated browser assets",
                    EvidenceKind = "generated_first_party",
                    SourcePaths = { "Web/ForgeTrust.RazorWire/assets/src/razorwire.ts" },
                    GeneratedPaths = { "Web/ForgeTrust.RazorWire/wwwroot/razorwire/razorwire.js" },
                    Reason = "Generated from first-party source.",
                    ReviewedOn = "2026-06-07",
                    Source = "RWPACK001",
                    RevalidateWhen = "RazorWire source changes."
                }
            }
        };

        var report = new PackageArtifactValidator().Validate(
            new PackagePublishPlan([
                new PackagePublishPlanEntry(
                    "Web/ForgeTrust.RazorWire/ForgeTrust.RazorWire.csproj",
                    "ForgeTrust.RazorWire",
                    PackagePublishDecision.Publish,
                    [],
                    IsTool: false)
            ]),
            artifactDirectory,
            PackageVersion,
            _repositoryRoot,
            inventory);

        var payloadResult = Assert.Single(Assert.Single(report.Entries).PayloadResults!);
        Assert.Equal("generated_first_party", payloadResult.EvidenceKind);
        Assert.Equal("audit_enforced", payloadResult.Status);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenDeclaredNoticePathIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                CreateReportGeneratorInventory()));

        Assert.Contains("ASPKG125", error.Message, StringComparison.Ordinal);
        Assert.Contains("THIRD-PARTY-NOTICES.md", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenNoticePathIsTooLarge()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = new byte[300 * 1024]
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                CreateReportGeneratorInventory()));

        Assert.Contains("ASPKG129", error.Message, StringComparison.Ordinal);
        Assert.Contains("too large", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenNoticePathIsNotUtf8()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = [0x52, 0xFF, 0xFE, 0x00]
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                CreateReportGeneratorInventory()));

        Assert.Contains("ASPKG130", error.Message, StringComparison.Ordinal);
        Assert.Contains("UTF-8", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenNoticePathUsesUtf16Bom()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.Unicode.GetPreamble()
                    .Concat(Encoding.Unicode.GetBytes("ReportGenerator 5.5.10 Apache-2.0"))
                    .ToArray()
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                CreateReportGeneratorInventory()));

        Assert.Contains("ASPKG130", error.Message, StringComparison.Ordinal);
        Assert.Contains("UTF-8", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenSourcePathIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                CreateReportGeneratorInventory()));

        Assert.Contains("ASPKG131", error.Message, StringComparison.Ordinal);
        Assert.Contains("source_paths", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenVersionSourceEvidenceIsIncomplete()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                CreateReportGeneratorInventory(versionSourceContains: null)));

        Assert.Contains("ASPKG132", error.Message, StringComparison.Ordinal);
        Assert.Contains("version_source_path", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenVersionSourcePathIsMissingButContainsIsSet()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                CreateReportGeneratorInventory(versionSourcePath: null)));

        Assert.Contains("ASPKG132", error.Message, StringComparison.Ordinal);
        Assert.Contains("version_source_contains", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenVersionSourcePathIsMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                CreateReportGeneratorInventory(versionSourcePath: "Missing.Packages.props")));

        Assert.Contains("ASPKG133", error.Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenVersionSourceTextIsStale()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.9" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/net10.0/any/reportgenerator/ReportGenerator.dll"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                CreateReportGeneratorInventory()));

        Assert.Contains("ASPKG134", error.Message, StringComparison.Ordinal);
        Assert.Contains("does not contain", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenGeneratedFirstPartyAuditOmitsGeneratedPaths()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Web/ForgeTrust.RazorWire/assets/src/razorwire.ts", "source");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.RazorWire",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["content/razorwire/razorwire.js"] = Encoding.UTF8.GetBytes("generated")
            });
        var inventory = new PackagePayloadInventory
        {
            Audits =
            {
                new PackagePayloadAuditRecord
                {
                    Id = "razorwire-generated-browser-assets",
                    PackageId = "ForgeTrust.RazorWire",
                    AppliesTo = { "content/razorwire/razorwire.js" },
                    MatchedRule = "embedded generated browser assets",
                    EvidenceKind = "generated_first_party",
                    SourcePaths = { "Web/ForgeTrust.RazorWire/assets/src/razorwire.ts" },
                    Reason = "Generated from first-party source.",
                    ReviewedOn = "2026-06-07",
                    Source = "RWPACK001",
                    RevalidateWhen = "RazorWire source changes."
                }
            }
        };

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.RazorWire/ForgeTrust.RazorWire.csproj",
                        "ForgeTrust.RazorWire",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("ASPKG137", error.Message, StringComparison.Ordinal);
        Assert.Contains("generated_paths", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenPayloadInventoryRequiresRepositoryRoot()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies);

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                payloadInventory: new PackagePayloadInventory()));

        Assert.Contains("requires a repository root", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenNoticePatternMatchesNoPayloads()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                CreateReportGeneratorInventory()));

        Assert.Contains("ASPKG124", error.Message, StringComparison.Ordinal);
        Assert.Contains("matched no package payload entries", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenGlobstarNoticePatternCannotMatchPayload()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Directory.Packages.props", """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.AppSurface.Cli",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["tools/reportgenerator/ReportGenerator"] = Encoding.UTF8.GetBytes("copied tool"),
                ["THIRD-PARTY-NOTICES.md"] = Encoding.UTF8.GetBytes("ReportGenerator 5.5.10 Apache-2.0")
            });
        var inventory = CreateReportGeneratorInventory();
        inventory.Notices[0].PayloadPatterns.Clear();
        inventory.Notices[0].PayloadPatterns.Add("tools/**/missing/ReportGenerator");

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                CreateCliPublishPlan(),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("ASPKG124", error.Message, StringComparison.Ordinal);
        Assert.Contains("tools/**/missing/ReportGenerator", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactValidator_ThrowsWhenAuditPatternMatchesNoPayloads()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        WriteFile("Web/ForgeTrust.RazorWire/assets/src/razorwire.ts", "source");
        WriteFile("Web/ForgeTrust.RazorWire/wwwroot/razorwire/razorwire.js", "generated");
        WritePackage(
            artifactDirectory,
            "ForgeTrust.RazorWire",
            PackageVersion,
            EmptyDependencies,
            rawEntries: new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["content/razorwire/razorwire.js"] = Encoding.UTF8.GetBytes("generated")
            });
        var inventory = new PackagePayloadInventory
        {
            Audits =
            {
                new PackagePayloadAuditRecord
                {
                    Id = "razorwire-generated-browser-assets",
                    PackageId = "ForgeTrust.RazorWire",
                    AppliesTo = { "content/razorwire/missing.js" },
                    MatchedRule = "embedded generated browser assets",
                    EvidenceKind = "generated_first_party",
                    SourcePaths = { "Web/ForgeTrust.RazorWire/assets/src/razorwire.ts" },
                    GeneratedPaths = { "Web/ForgeTrust.RazorWire/wwwroot/razorwire/razorwire.js" },
                    Reason = "Generated from first-party source.",
                    ReviewedOn = "2026-06-07",
                    Source = "RWPACK001",
                    RevalidateWhen = "RazorWire source changes."
                }
            }
        };

        var error = Assert.Throws<PackageIndexException>(
            () => new PackageArtifactValidator().Validate(
                new PackagePublishPlan([
                    new PackagePublishPlanEntry(
                        "Web/ForgeTrust.RazorWire/ForgeTrust.RazorWire.csproj",
                        "ForgeTrust.RazorWire",
                        PackagePublishDecision.Publish,
                        [],
                        IsTool: false)
                ]),
                artifactDirectory,
                PackageVersion,
                _repositoryRoot,
                inventory));

        Assert.Contains("ASPKG127", error.Message, StringComparison.Ordinal);
        Assert.Contains("matched no package payload entries", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackagePayloadInventoryLoader_ThrowsForMalformedYaml()
    {
        var error = Assert.Throws<PackageIndexException>(
            () => new PackagePayloadInventoryLoader().Parse(
                """
                schema_version: 1
                notices:
                  - id: broken
                    package_id: [
                """));

        Assert.Contains("could not be parsed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Problem:", error.Message, StringComparison.Ordinal);
        Assert.Contains("Fix:", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackagePayloadInventoryLoader_ThrowsForEmptyYaml()
    {
        var error = Assert.Throws<PackageIndexException>(
            () => new PackagePayloadInventoryLoader().Parse(""));

        Assert.Contains("is empty", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackagePayloadInventoryLoader_ThrowsForUnsupportedSchemaVersion()
    {
        var error = Assert.Throws<PackageIndexException>(
            () => new PackagePayloadInventoryLoader().Parse(
                """
                schema_version: 2
                notices:
                  - id: reportgenerator
                    package_id: ForgeTrust.AppSurface.Cli
                    component: ReportGenerator
                    version: 5.5.10
                    license: Apache-2.0
                    source_url: https://github.com/danielpalme/ReportGenerator
                    payload_patterns:
                      - tools/**/reportgenerator/**
                    notice_paths:
                      - THIRD-PARTY-NOTICES.md
                    markers:
                      - ReportGenerator
                """));

        Assert.Contains("schema_version: 1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackagePayloadInventoryLoader_ThrowsForNoRecords()
    {
        var error = Assert.Throws<PackageIndexException>(
            () => new PackagePayloadInventoryLoader().Parse(
                """
                schema_version: 1
                """));

        Assert.Contains("at least one notice or audit record", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackagePayloadInventoryLoader_ThrowsForIncompleteNoticeRecord()
    {
        var error = Assert.Throws<PackageIndexException>(
            () => new PackagePayloadInventoryLoader().Parse(
                """
                schema_version: 1
                notices:
                  - id: incomplete
                    package_id: ForgeTrust.AppSurface.Cli
                    component: ReportGenerator
                    version: 5.5.10
                    license: Apache-2.0
                    source_url: https://github.com/danielpalme/ReportGenerator
                    payload_patterns:
                      - tools/**/reportgenerator/**
                    notice_paths:
                      - THIRD-PARTY-NOTICES.md
                """));

        Assert.Contains("markers", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackagePayloadInventoryLoader_ThrowsForIncompleteAuditRecord()
    {
        var error = Assert.Throws<PackageIndexException>(
            () => new PackagePayloadInventoryLoader().Parse(
                """
                schema_version: 1
                audits:
                  - id: incomplete-audit
                    package_id: ForgeTrust.RazorWire
                    applies_to:
                      - content/razorwire/razorwire.js
                    evidence_kind: generated_first_party
                    reason: Generated assets.
                    reviewed_on: 2026-06-07
                    source: test
                    revalidate_when: source changes.
                """));

        Assert.Contains("source_paths", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackagePayloadInventoryLoader_ThrowsForWhitespaceAuditField()
    {
        var error = Assert.Throws<PackageIndexException>(
            () => new PackagePayloadInventoryLoader().Parse(
                """
                schema_version: 1
                audits:
                  - id: whitespace-audit
                    package_id: ForgeTrust.RazorWire
                    applies_to:
                      - content/razorwire/razorwire.js
                    evidence_kind: manual_audit
                    source_paths:
                      - Web/ForgeTrust.RazorWire/assets/src/razorwire.ts
                    reason: " "
                    reviewed_on: 2026-06-12
                    source: test
                    revalidate_when: source changes.
                """));

        Assert.Contains("reason", error.Message, StringComparison.Ordinal);
        Assert.Contains("required payload evidence is missing", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackagePayloadInventoryLoader_ThrowsForDuplicateRecordIds()
    {
        var error = Assert.Throws<PackageIndexException>(
            () => new PackagePayloadInventoryLoader().Parse(
                """
                schema_version: 1
                notices:
                  - id: duplicate
                    package_id: ForgeTrust.AppSurface.Cli
                    component: ReportGenerator
                    version: 5.5.10
                    license: Apache-2.0
                    source_url: https://github.com/danielpalme/ReportGenerator
                    payload_patterns:
                      - tools/**/reportgenerator/**
                    notice_paths:
                      - THIRD-PARTY-NOTICES.md
                    markers:
                      - ReportGenerator
                audits:
                  - id: duplicate
                    package_id: ForgeTrust.RazorWire
                    applies_to:
                      - lib/**/ForgeTrust.RazorWire.dll
                    evidence_kind: generated_first_party
                    source_paths:
                      - Web/ForgeTrust.RazorWire/assets/src/razorwire.ts
                    reason: Generated assets.
                    reviewed_on: 2026-06-07
                    source: test
                    revalidate_when: source changes.
                """));

        Assert.Contains("duplicate record id", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackagePayloadInventoryLoader_ThrowsWhenGeneratedFirstPartyAuditOmitsGeneratedPaths()
    {
        var error = Assert.Throws<PackageIndexException>(
            () => new PackagePayloadInventoryLoader().Parse(
                """
                schema_version: 1
                audits:
                  - id: generated-without-output
                    package_id: ForgeTrust.RazorWire
                    applies_to:
                      - lib/**/ForgeTrust.RazorWire.dll
                    evidence_kind: generated_first_party
                    source_paths:
                      - Web/ForgeTrust.RazorWire/assets/src/razorwire.ts
                    reason: Generated assets.
                    reviewed_on: 2026-06-07
                    source: test
                    revalidate_when: source changes.
                """));

        Assert.Contains("generated_paths", error.Message, StringComparison.Ordinal);
        Assert.Contains("generated-without-output", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackagePayloadInventoryLoader_LoadAsyncReadsDefaultInventoryPath()
    {
        await WriteFileAsync("packages/third-party-payloads.yml",
            """
            schema_version: 1
            notices:
              - id: reportgenerator
                package_id: ForgeTrust.AppSurface.Cli
                component: ReportGenerator
                version: 5.5.10
                license: Apache-2.0
                source_url: https://github.com/danielpalme/ReportGenerator
                payload_patterns:
                  - tools/**/reportgenerator/**
                notice_paths:
                  - THIRD-PARTY-NOTICES.md
                markers:
                  - ReportGenerator
            """);

        var inventory = await new PackagePayloadInventoryLoader().LoadAsync(_repositoryRoot);

        var notice = Assert.Single(inventory.Notices);
        Assert.Equal("reportgenerator", notice.Id);
    }

    [Fact]
    public async Task PackagePayloadInventoryLoader_ThrowsWhenDefaultInventoryIsMissing()
    {
        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => new PackagePayloadInventoryLoader().LoadAsync(_repositoryRoot));

        Assert.Contains("does not exist", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("packages/third-party-payloads.yml", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/tmp/inventory.yml")]
    [InlineData("\\tmp\\inventory.yml")]
    [InlineData("C:\\tmp\\inventory.yml")]
    public void PackagePayloadInventoryLoader_RejectsRootedInventoryPath(string inventoryPath)
    {
        var error = Assert.Throws<PackageIndexException>(
            () => PackagePayloadInventoryLoader.ResolveInventoryPath(_repositoryRoot, inventoryPath));

        Assert.Contains("repository-relative", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackagePayloadInventoryLoader_ResolvesRelativeInventoryPath()
    {
        var inventoryPath = PackagePayloadInventoryLoader.ResolveInventoryPath(
            _repositoryRoot,
            "packages/third-party-payloads.yml");

        Assert.Equal(CombineSafeChildPath(_repositoryRoot, "packages/third-party-payloads.yml"), inventoryPath);
    }

    [Fact]
    public void PackageVersionValidator_AppliesReleaseClassificationPolicy()
    {
        PackageVersionValidator.RequirePrerelease("1.2.3-ci.4");
        PackageVersionValidator.Require("1.2.3", PackageVersionPolicy.StableOnly);
        PackageVersionValidator.Require("1.2.3", PackageVersionPolicy.StableOrPrereleaseNoBuildMetadata);
        PackageVersionValidator.Require("1.2.3-ci.4", PackageVersionPolicy.PrereleaseOnly);
        PackageVersionValidator.Require("1.2.3-ci.4", PackageVersionPolicy.StableOrPrereleaseNoBuildMetadata);

        var stableOnPrereleaseLane = Assert.Throws<PackageIndexException>(
            () => PackageVersionValidator.Require("1.2.3", PackageVersionPolicy.PrereleaseOnly));
        var prereleaseOnStableLane = Assert.Throws<PackageIndexException>(
            () => PackageVersionValidator.Require("1.2.3-ci.4", PackageVersionPolicy.StableOnly));
        var buildMetadata = Assert.Throws<PackageIndexException>(
            () => PackageVersionValidator.Require("1.2.3-ci.4+sha", PackageVersionPolicy.StableOrPrereleaseNoBuildMetadata));

        Assert.Contains("prerelease", stableOnPrereleaseLane.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stable", prereleaseOnStableLane.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("build metadata", buildMetadata.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" 1.2.3")]
    [InlineData("1.2.3 ")]
    [InlineData("01.2.3")]
    [InlineData("1.02.3")]
    [InlineData("1.2.03")]
    [InlineData("1.two.3-ci.4")]
    [InlineData("1.2-ci.4")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-rc..1")]
    [InlineData("1.2.3-01")]
    [InlineData("1.2.3-rc.01")]
    [InlineData("1.2.3-rc 1")]
    public void PackageVersionValidator_RejectsMissingOrMalformedSemVerCore(string packageVersion)
    {
        var error = Assert.Throws<PackageIndexException>(
            () => PackageVersionValidator.Require(packageVersion, PackageVersionPolicy.StableOrPrereleaseNoBuildMetadata));

        Assert.Contains("Package version", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackagePublishLedgerRenderer_LabelsStablePublishLogs()
    {
        var markdown = new PackagePublishLedgerRenderer().RenderMarkdown(new PackagePublishLedger(
            "1.2.3",
            "https://api.nuget.org/v3/index.json",
            [
                new PackagePublishLedgerEntry(
                    "ForgeTrust.AppSurface.Web",
                    "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                    "ForgeTrust.AppSurface.Web.1.2.3.nupkg",
                    PackagePublishStatus.Pushed,
                    0,
                    string.Empty)
            ]));

        Assert.Contains("# NuGet stable publish ledger", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactReportRenderer_RendersEveryPublishDecision()
    {
        var markdown = PackageArtifactReportRenderer.RenderMarkdown(new PackageArtifactValidationReport(
            PackageVersion,
            [
                new PackageArtifactValidationReportEntry(
                    "ForgeTrust.AppSurface.Web",
                    "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                    PackagePublishDecision.Publish,
                    []),
                new PackageArtifactValidationReportEntry(
                    "ForgeTrust.AppSurface.Web.OpenApi",
                    "Web/ForgeTrust.AppSurface.Web.OpenApi/ForgeTrust.AppSurface.Web.OpenApi.csproj",
                    PackagePublishDecision.SupportPublish,
                    ["ForgeTrust.AppSurface.Web"]),
                new PackageArtifactValidationReportEntry(
                    "ForgeTrust.AppSurface.Example",
                    "examples/Example.csproj",
                    PackagePublishDecision.DoNotPublish,
                    []),
                new PackageArtifactValidationReportEntry(
                    "ForgeTrust.AppSurface.Experimental",
                    "experimental/Experimental.csproj",
                    (PackagePublishDecision)999,
                    [],
                    PayloadResults:
                    [
                        new PackagePayloadValidationResult(
                            "ForgeTrust.AppSurface.Experimental",
                            "generated-fixture",
                            "generated browser assets",
                            "generated_first_party",
                            "audit_enforced",
                            ["content/app/app.min.js"],
                            [],
                            "")
                    ]),
                new PackageArtifactValidationReportEntry(
                    "ForgeTrust.AppSurface.EmptyPayload",
                    "experimental/EmptyPayload.csproj",
                    PackagePublishDecision.Publish,
                    [])
            ]));

        Assert.Contains("`publish`", markdown, StringComparison.Ordinal);
        Assert.Contains("`support_publish`", markdown, StringComparison.Ordinal);
        Assert.Contains("`do_not_publish`", markdown, StringComparison.Ordinal);
        Assert.Contains("`999`", markdown, StringComparison.Ordinal);
        Assert.Contains("`ForgeTrust.AppSurface.Web`", markdown, StringComparison.Ordinal);
        Assert.Contains("| `ForgeTrust.AppSurface.Example` | `examples/Example.csproj` | `do_not_publish` | - | none |", markdown, StringComparison.Ordinal);
        Assert.Contains("`generated-fixture`", markdown, StringComparison.Ordinal);
        Assert.Contains("| `ForgeTrust.AppSurface.EmptyPayload` | `experimental/EmptyPayload.csproj` | `publish` | - | none | 0 |", markdown, StringComparison.Ordinal);
        Assert.Contains("| `ForgeTrust.AppSurface.Experimental` | `generated-fixture` | generated browser assets | `generated_first_party` | `audit_enforced` | `content/app/app.min.js` | - | - |", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageArtifactReportRenderer_RendersDocsConsumerProofSection()
    {
        var report = new PackageArtifactValidationReport(PackageVersion, []);
        var docsProof = new DocsPackageConsumerProofReport(
            PackageVersion,
            "/tmp/docs-proof",
            "https://api.nuget.org/v3/index.json",
            new DocsPackageConsumerProofSelectedArtifact(
                "ForgeTrust.AppSurface.Docs",
                "Web/ForgeTrust.AppSurface.Docs/ForgeTrust.AppSurface.Docs.csproj",
                "/tmp/ForgeTrust.AppSurface.Docs.nupkg",
                "sha512"),
            "/tmp/docs-proof/consumer/NuGet.config",
            "/tmp/docs-proof/consumer/Docs.ConsumerProof.csproj",
            "/tmp/docs-proof/consumer/packages.lock.json",
            "/tmp/docs-proof/consumer/obj/project.assets.json",
            ["AngleSharp", "AngleSharp.Css", "HtmlSanitizer"],
            "/tmp/docs-proof/logs",
            [],
            new DocsPackageConsumerGraphVerification(
                "/tmp/docs-proof/consumer/obj/project.assets.json",
                "/tmp/docs-proof/consumer/packages.lock.json",
                [new DocsPackageConsumerProofResolvedPackage("HtmlSanitizer", "11.0.103")]),
            string.Empty,
            "dotnet run -- verify-packages");

        var markdown = PackageArtifactReportRenderer.RenderMarkdown(report, docsProofReport: docsProof);

        Assert.Contains("## Docs package consumer proof", markdown, StringComparison.Ordinal);
        Assert.Contains("Selected artifact SHA-512: `sha512`", markdown, StringComparison.Ordinal);
        Assert.Contains("| `HtmlSanitizer` | `11.0.103` |", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_RunsCoverageCommandsAndTreatsFailingGateAsSuccess()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(PackageVersion, createFailingGateReports: true);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.True(report.Succeeded, report.FirstFailure);
        Assert.Equal(
            [
                "dotnet new tool-manifest",
                "dotnet tool install",
                "appsurface --version",
                "appsurface deployment gcp-cloud-run observe-execution --help",
                "dotnet restore Cloud Run API consumer",
                "dotnet build Cloud Run API consumer",
                "dotnet run Cloud Run API consumer",
                "appsurface release compose preview",
                "appsurface release compose apply",
                "appsurface canary poll --help",
                "appsurface canary poll pass",
                "appsurface canary poll non-pass",
                "appsurface coverage run",
                "appsurface coverage run msbuild",
                "appsurface coverage merge",
                "appsurface coverage gate",
                "appsurface coverage gate patch targets",
                "appsurface coverage gate patch-target cleanup",
                "appsurface coverage gate"
            ],
            commandRunner.Requests
                .Where(request => request.OperationName is "dotnet new tool-manifest" or "dotnet tool install" or "appsurface --version" or "appsurface deployment gcp-cloud-run observe-execution --help" or "dotnet restore Cloud Run API consumer" or "dotnet build Cloud Run API consumer" or "dotnet run Cloud Run API consumer" or "appsurface release compose preview" or "appsurface release compose apply" or "appsurface canary poll --help" or "appsurface canary poll pass" or "appsurface canary poll non-pass" or "appsurface coverage run" or "appsurface coverage run msbuild" or "appsurface coverage merge" or "appsurface coverage gate" or "appsurface coverage gate patch targets" or "appsurface coverage gate patch-target cleanup")
                .Select(request => request.OperationName)
                .ToArray());
        var coverageRunRequest = Assert.Single(commandRunner.Requests, request => request.OperationName == "appsurface coverage run");
        Assert.Contains("--exclude-test-project", coverageRunRequest.Arguments);
        Assert.Contains("**/Smoke.Browser.Tests.csproj", coverageRunRequest.Arguments);
        var patchTargetGateRequest = Assert.Single(
            commandRunner.Requests,
            request => request.OperationName == "appsurface coverage gate patch targets");
        Assert.Equal(
            patchTargetGateRequest.WorkingDirectory,
            ReadOption(patchTargetGateRequest.Arguments, "--repository-root"));
        Assert.Contains(
            "Smoke.Browser.Tests/Smoke.Browser.Tests.csproj",
            report.Commands.Single(command => command.OperationName == "appsurface coverage run").StandardOutput,
            StringComparison.Ordinal);
        Assert.Contains(
            report.Artifacts,
            artifact => artifact.Description == "excluded project 'Smoke.Browser.Tests' produced no coverage artifacts" && artifact.Exists);
        var releasePreview = report.Commands.Single(command => command.OperationName == "appsurface release compose preview");
        var releaseApply = report.Commands.Single(command => command.OperationName == "appsurface release compose apply");
        Assert.Contains("Preview only. Would write releases/v1.4.0.md", releasePreview.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Wrote composed release note to releases/v1.4.0.md.", releaseApply.StandardOutput, StringComparison.Ordinal);
        var canaryPassRequest = Assert.Single(commandRunner.Requests, request => request.OperationName == "appsurface canary poll pass");
        var canaryNonPassRequest = Assert.Single(commandRunner.Requests, request => request.OperationName == "appsurface canary poll non-pass");
        Assert.All(
            commandRunner.Requests.Where(request => request.OperationName.StartsWith("appsurface", StringComparison.Ordinal)),
            request => Assert.Equal(["tool", "run", "appsurface", "--"], request.Arguments.Take(4).ToArray()));
        Assert.All(
            commandRunner.Requests.Where(request => request.OperationName is "appsurface canary poll pass" or "appsurface canary poll non-pass"),
            request => Assert.Equal("30s", ReadOption(request.Arguments, "--timeout")));
        Assert.All([canaryPassRequest, canaryNonPassRequest], request =>
        {
            Assert.Contains("--marker-env", request.Arguments);
            Assert.Contains("APPSURFACE_PACKAGE_PROOF_MARKER", request.Arguments);
            Assert.Contains("--bearer-token-env", request.Arguments);
            Assert.Contains("APPSURFACE_PACKAGE_PROOF_TOKEN", request.Arguments);
            Assert.NotNull(request.Environment);
            Assert.Equal("package-proof-marker", request.Environment["APPSURFACE_PACKAGE_PROOF_MARKER"]);
            Assert.Equal("package-proof-token", request.Environment["APPSURFACE_PACKAGE_PROOF_TOKEN"]);
        });
        var canaryNonPass = report.Commands.Single(command => command.OperationName == "appsurface canary poll non-pass");
        Assert.True(canaryNonPass.ExpectedNonZeroExitCode);
        Assert.Equal(3, canaryNonPass.ExitCode);
        Assert.Contains("\"outcome\":\"stale\"", canaryNonPass.StandardOutput, StringComparison.Ordinal);
        var addPackageRequest = Assert.Single(commandRunner.Requests, request => request.OperationName == "dotnet add package");
        Assert.DoesNotContain("--configfile", addPackageRequest.Arguments);
        Assert.True(File.Exists(CombineSafeChildPath(report.WorkDirectory, "consumer/NuGet.config")));
        var failingGate = report.Commands.Last();
        Assert.True(failingGate.ExpectedNonZeroExitCode);
        Assert.True(failingGate.Succeeded);
        Assert.Equal(1, failingGate.ExitCode);
        Assert.All(report.Commands, command =>
        {
            Assert.True(File.Exists(command.StandardOutputPath));
            Assert.True(File.Exists(command.StandardErrorPath));
        });
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "failing gate JSON report" && artifact.Exists);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "failing gate Markdown report" && artifact.Exists);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "patch-target gate patch-target JSON" && artifact.Exists);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "patch-target gate patch-target Markdown" && artifact.Exists);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "patch-target gate JSON schema and uncovered target" && artifact.Exists);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "patch-target gate Markdown structure and uncovered target" && artifact.Exists);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "nonpatch gate removes patch-target JSON" && artifact.Exists);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "nonpatch gate removes patch-target Markdown" && artifact.Exists);
    }

    [Theory]
    [InlineData("help-exit", "appsurface deployment gcp-cloud-run observe-execution --help", "", "", "Expected exit code 0")]
    [InlineData("help-bundle-option", "", "USAGE --execution <resource> --poll-interval <duration>", "", "describe bundle, execution, and polling options")]
    [InlineData("help-execution-option", "", "USAGE --bundle-dir <directory> --poll-interval <duration>", "", "describe bundle, execution, and polling options")]
    [InlineData("help-poll-option", "", "USAGE --bundle-dir <directory> --execution <resource>", "", "describe bundle, execution, and polling options")]
    [InlineData("consumer-restore", "dotnet restore Cloud Run API consumer", "", "", "Expected exit code 0")]
    [InlineData("consumer-build", "dotnet build Cloud Run API consumer", "", "", "Expected exit code 0")]
    [InlineData("consumer-run", "dotnet run Cloud Run API consumer", "", "", "Expected exit code 0")]
    [InlineData("consumer-output", "", "", "unexpected consumer output", "instantiate the public observer and bounded-reader contracts")]
    public async Task CoverageCliConsumerProofWorkflow_StopsWhenCloudRunConsumerHelpOrExecutionProofFails(
        string scenario,
        string failOperationName,
        string executionHelpOutput,
        string consumerRunOutput,
        string expectedFailure)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            failOperationName: string.IsNullOrEmpty(failOperationName) ? null : failOperationName,
            executionHelpOutput: string.IsNullOrEmpty(executionHelpOutput) ? null : executionHelpOutput,
            consumerRunOutput: string.IsNullOrEmpty(consumerRunOutput) ? null : consumerRunOutput);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded, scenario);
        Assert.Contains(expectedFailure, report.FirstFailure, StringComparison.Ordinal);
        var failedCommand = report.Commands[^1];
        Assert.False(failedCommand.Succeeded);
        if (scenario.StartsWith("help-", StringComparison.Ordinal) && scenario != "help-exit")
        {
            Assert.Equal("appsurface deployment gcp-cloud-run observe-execution --help", failedCommand.OperationName);
            Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "dotnet restore Cloud Run API consumer");
        }
        else if (scenario == "help-exit")
        {
            Assert.Equal("appsurface deployment gcp-cloud-run observe-execution --help", failedCommand.OperationName);
            Assert.Equal(2, failedCommand.ExitCode);
            Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "dotnet restore Cloud Run API consumer");
        }
        else
        {
            Assert.Contains(commandRunner.Requests, request => request.OperationName == "appsurface deployment gcp-cloud-run observe-execution --help");
            var expectedLastOperation = scenario switch
            {
                "consumer-restore" => "dotnet restore Cloud Run API consumer",
                "consumer-build" => "dotnet build Cloud Run API consumer",
                "consumer-run" or "consumer-output" => "dotnet run Cloud Run API consumer",
                _ => throw new InvalidOperationException($"Unexpected scenario '{scenario}'.")
            };
            Assert.Equal(expectedLastOperation, failedCommand.OperationName);
            Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface release compose preview");
        }
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_ReportsMissingReleaseComposeOutput()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            createReleaseOutput: false);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        var releaseApply = Assert.Single(report.Commands, command => command.OperationName == "appsurface release compose apply");
        Assert.False(releaseApply.Succeeded);
        Assert.Equal("Expected packaged release composition to create the explicit output file.", releaseApply.FailureReason);
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface canary poll --help");
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_StopsBeforeCompatibilityRunWhenRawSemanticProofFails()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            createInvalidRawCoverage: true);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains(report.SemanticProof!.Failures, failure => failure.Code == "CPV008" && failure.Scope == "raw");
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface coverage run msbuild");
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface coverage merge");
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName.StartsWith("appsurface coverage gate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_ReportsMissingSelectedRawCoberturaArtifact()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            createMissingSelectedRawCoverage: true);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains(report.SemanticProof!.Failures, failure => failure.Code == "CPV001" && failure.Scope == "raw");
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "coverage run Smoke.Tests manifest" && artifact.Exists);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "coverage run Smoke.Tests Cobertura" && !artifact.Exists);
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface coverage run msbuild");
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName.StartsWith("appsurface coverage gate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_StopsBeforeGatesWhenMergedSemanticProofLosesCoverage()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            createMergedCoverageLoss: true);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains(report.SemanticProof!.Failures, failure => failure.Code == "CPV008" && failure.Scope == "merged");
        Assert.Contains("Calculator.Sign line 7", report.FirstFailure, StringComparison.Ordinal);
        Assert.Contains(commandRunner.Requests, request => request.OperationName == "appsurface coverage merge");
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName.StartsWith("appsurface coverage gate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_RecordsMissingMergedArtifactAsSemanticCpv003BeforeGates()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            createCoverageMergeArtifacts: false);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains(report.SemanticProof!.Failures, failure => failure.Code == "CPV003" && failure.Scope == "merged");
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "coverage merge Cobertura" && !artifact.Exists);
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName.StartsWith("appsurface coverage gate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_ReportsShardCopyIoFailureAsStructuredCpv011()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            createShardDirectoryFile: true);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains(report.SemanticProof!.Failures, failure => failure.Code == "CPV011" && failure.Scope == "raw-to-merged");
        Assert.Contains("could not be copied", report.FirstFailure, StringComparison.Ordinal);
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface coverage merge");
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName.StartsWith("appsurface coverage gate", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("preview")]
    [InlineData("apply")]
    [InlineData("content")]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenPackagedReleaseCompositionCannotBeVerified(string failureMode)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            reportedPackageVersion: failureMode == "version" ? "0.0.0-wrong" : null,
            releasePreviewOutput: failureMode == "preview" ? "unexpected preview" : null,
            releaseApplyOutput: failureMode == "apply" ? "unexpected apply" : null,
            releaseOutputContents: failureMode == "content" ? "# Invalid composed release note" : null);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, $"coverage-proof-release-{failureMode}"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains(
            failureMode switch
            {
                "version" => "Expected 'appsurface --version'",
                "preview" => "Expected packaged release composition to preview",
                "apply" => "Expected packaged release composition to confirm",
                _ => "Expected packaged release composition to write the consumer entry",
            },
            report.FirstFailure,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("coverage-patch-targets.json", "nonpatch gate removes patch-target JSON")]
    [InlineData("coverage-patch-targets.md", "nonpatch gate removes patch-target Markdown")]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenNonpatchGateLeavesPatchTargetDirectory(
        string stalePatchTargetDirectoryName,
        string expectedArtifactDescription)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            stalePatchTargetDirectoryName: stalePatchTargetDirectoryName);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains(
            report.Artifacts,
            artifact => artifact.Description == expectedArtifactDescription && !artifact.Exists);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{")]
    [InlineData("{\"schemaVersion\":1,\"targets\":[{\"path\":\"Smoke/Calculator.cs\",\"reasons\":[\"uncovered-line\"]}]}")]
    [InlineData("{\"schemaVersion\":1,\"targets\":[{\"path\":false,\"line\":9,\"reasons\":[\"uncovered-line\"],\"lineCovered\":false,\"conditions\":null,\"gateDimensions\":[\"patchLine\"]}]}")]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenPatchTargetArtifactViolatesTheTargetContract(string patchTargetJson)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            patchTargetJson: patchTargetJson);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains(
            report.Artifacts,
            artifact => artifact.Description == "patch-target gate JSON schema and uncovered target" && !artifact.Exists);
    }

    [Theory]
    [InlineData("# Patch Coverage Targets\n")]
    [InlineData("# Patch Coverage Targets\r\n\r\n## `Smoke/Calculator.cs`\r\n")]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenPatchTargetMarkdownViolatesTheTargetContract(string patchTargetMarkdown)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            patchTargetMarkdown: patchTargetMarkdown);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains(
            report.Artifacts,
            artifact => artifact.Description == "patch-target gate Markdown structure and uncovered target" && !artifact.Exists);
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenCanaryHelpDoesNotDescribeBothEnvironmentOptions()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            canaryHelpOutput: "USAGE\nappsurface canary poll --marker-env <variable>");
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("environment-sourced marker and bearer-token options", report.FirstFailure, StringComparison.Ordinal);
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface canary poll pass");
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenCanaryPassOutputIsNotSafePassJson()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            canaryPassOutput: "{\"outcome\":\"stale\"}");
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("safe pass outcome", report.FirstFailure, StringComparison.Ordinal);
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface canary poll non-pass");
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenCanaryPollDoesNotReachLoopbackFixture()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            sendCanaryRequests: false);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("send one valid request", report.FirstFailure, StringComparison.Ordinal);
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface canary poll non-pass");
    }

    [Theory]
    [InlineData("{\"outcome\":\"pass\"}\n{}", "")]
    [InlineData("{\"outcome\":\"pass\",\"summary\":\"package-proof-token\"}", "")]
    [InlineData("{\"outcome\":\"pass\"}", "package-proof-marker")]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenCanaryPassOutputIsNotOneSecretSafeTerminalJsonResult(
        string canaryPassOutput,
        string canaryPassError)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            canaryPassOutput: canaryPassOutput,
            canaryPassError: canaryPassError);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("safe pass outcome", report.FirstFailure, StringComparison.Ordinal);
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface canary poll non-pass");
    }

    [Theory]
    [InlineData("{\"outcome\":\"stale\"}\n{}", "")]
    [InlineData("{\"outcome\":\"stale\"}", "package-proof-token")]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenCanaryNonPassOutputIsNotOneSecretSafeTerminalJsonResult(
        string canaryNonPassOutput,
        string canaryNonPassError)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            canaryNonPassOutput: canaryNonPassOutput,
            canaryNonPassError: canaryNonPassError);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("safe stale non-pass outcome", report.FirstFailure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_CanaryFixtureRequiresCredentialsAndReturnsPassThenStale()
    {
        await using var unauthorizedFixture = CoverageCliConsumerProofWorkflow.CanaryProofFixture.Start();
        using var client = new HttpClient();
        using var unauthorizedRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"{unauthorizedFixture.BaseUrl}/_appsurface/canaries/package.consumer-proof");
        using var unauthorizedResponse = await client.SendAsync(unauthorizedRequest);
        var unauthorizedBody = await unauthorizedResponse.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthorizedResponse.StatusCode);
        Assert.Equal("{}", unauthorizedBody);

        using var unexpectedMethodRequest = CreateCanaryFixtureRequest(unauthorizedFixture.BaseUrl);
        unexpectedMethodRequest.Method = HttpMethod.Post;
        using var unexpectedMethodResponse = await client.SendAsync(unexpectedMethodRequest);
        var unexpectedMethodBody = await unexpectedMethodResponse.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unexpectedMethodResponse.StatusCode);
        Assert.Equal("{}", unexpectedMethodBody);

        using var unexpectedPathRequest = CreateCanaryFixtureRequest(unauthorizedFixture.BaseUrl);
        unexpectedPathRequest.RequestUri = new Uri($"{unauthorizedFixture.BaseUrl}/_appsurface/canaries/not-package.consumer-proof");
        using var unexpectedPathResponse = await client.SendAsync(unexpectedPathRequest);
        var unexpectedPathBody = await unexpectedPathResponse.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unexpectedPathResponse.StatusCode);
        Assert.Equal("{}", unexpectedPathBody);

        await using var fixture = CoverageCliConsumerProofWorkflow.CanaryProofFixture.Start();

        using var firstRequest = CreateCanaryFixtureRequest(fixture.BaseUrl);
        using var firstResponse = await client.SendAsync(firstRequest);
        var firstBody = await firstResponse.Content.ReadAsStringAsync();

        using var secondRequest = CreateCanaryFixtureRequest(fixture.BaseUrl);
        using var secondResponse = await client.SendAsync(secondRequest);
        var secondBody = await secondResponse.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Contains("\"status\":\"pass\"", firstBody, StringComparison.Ordinal);
        Assert.Equal(System.Net.HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.Contains("\"status\":\"stale\"", secondBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenIntentionalGateDoesNotWriteReports()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(PackageVersion, createFailingGateReports: false);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("did not write both gate reports", report.FirstFailure, StringComparison.Ordinal);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "failing gate JSON report" && !artifact.Exists);
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_ReturnsFailureReportWhenCliPackageCannotBeSelected()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var commandRunner = new CoverageProofRecordingCommandRunner(PackageVersion, createFailingGateReports: true);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            new PackageArtifactValidationReport(PackageVersion, []),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("requires validated package", report.FirstFailure, StringComparison.Ordinal);
        Assert.Null(report.SelectedArtifact);
        Assert.Empty(commandRunner.Requests);
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_ReturnsFailureReportWhenWorkDirectoryIsUnsafe()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(PackageVersion, createFailingGateReports: true);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                artifactDirectory,
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("not a safe deletion target", report.FirstFailure, StringComparison.Ordinal);
        Assert.NotNull(report.SelectedArtifact);
        Assert.Empty(commandRunner.Requests);
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_StopsAfterFirstRequiredCommandFailure()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new RecordingExternalCommandRunner([
            new ExternalCommandResult(2, "template stdout", "template stderr")
        ]);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        var command = Assert.Single(report.Commands);
        Assert.False(report.Succeeded);
        Assert.Equal("dotnet new sln", command.OperationName);
        Assert.Equal(2, command.ExitCode);
        Assert.Contains("Expected exit code 0", report.FirstFailure, StringComparison.Ordinal);
        Assert.True(File.Exists(command.StandardOutputPath));
        Assert.True(File.Exists(command.StandardErrorPath));
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenInstalledCliVersionDoesNotMatchPackageVersion()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner("0.0.0-wrong", createFailingGateReports: true);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("Expected 'appsurface --version'", report.FirstFailure, StringComparison.Ordinal);
        Assert.Equal("appsurface --version", report.Commands.Last().OperationName);
        Assert.Contains(commandRunner.Requests, request => request.OperationName == "dotnet tool install");
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface coverage run");
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenCoverageRunArtifactsAreMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            createCoverageRunArtifacts: false);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("coverage run merged Cobertura", report.FirstFailure, StringComparison.Ordinal);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "coverage run merged Cobertura" && !artifact.Exists);
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface coverage merge");
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenMsbuildCoverageRunArtifactsAreMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            createCoverageMsbuildRunArtifacts: false);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("coverage run msbuild merged Cobertura", report.FirstFailure, StringComparison.Ordinal);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "coverage run msbuild merged Cobertura" && !artifact.Exists);
        Assert.Contains(commandRunner.Requests, request => request.OperationName == "appsurface coverage run msbuild");
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface coverage merge");
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenCoverageRunDoesNotReportSentinelExclusion()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            emitCoverageRunExclusionEvidence: false);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("did not report excluded sentinel", report.FirstFailure, StringComparison.Ordinal);
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface coverage merge");
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenExcludedProjectWritesCoverageArtifacts()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            createExcludedProjectArtifacts: true);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("excluded project 'Smoke.Browser.Tests' produced no coverage artifacts", report.FirstFailure, StringComparison.Ordinal);
        Assert.DoesNotContain(commandRunner.Requests, request => request.OperationName == "appsurface coverage merge");
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenCoverageMergeArtifactsAreMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            createCoverageMergeArtifacts: false);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("coverage merge Cobertura", report.FirstFailure, StringComparison.Ordinal);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "coverage merge Cobertura" && !artifact.Exists);
        Assert.DoesNotContain(
            commandRunner.Requests,
            request => request.OperationName == "appsurface coverage gate"
                && request.TimeoutDescription.Contains("passing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenPassingGateArtifactsAreMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            createPassingGateReports: false);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("passing gate JSON report", report.FirstFailure, StringComparison.Ordinal);
        Assert.Contains(report.Artifacts, artifact => artifact.Description == "passing gate JSON report" && !artifact.Exists);
        Assert.DoesNotContain(
            commandRunner.Requests,
            request => request.OperationName == "appsurface coverage gate"
                && request.TimeoutDescription.Contains("intentionally failing", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("dotnet new classlib", null)]
    [InlineData("dotnet new xunit", null)]
    [InlineData("dotnet new xunit msbuild", null)]
    [InlineData("dotnet new xunit sentinel", null)]
    [InlineData("dotnet sln add", null)]
    [InlineData("dotnet add reference", null)]
    [InlineData("dotnet add reference msbuild", null)]
    [InlineData("dotnet add package", null)]
    [InlineData("dotnet add msbuild package", null)]
    [InlineData("dotnet new tool-manifest", null)]
    [InlineData("dotnet tool install", null)]
    [InlineData("appsurface --version", null)]
    [InlineData("appsurface release compose preview", null)]
    [InlineData("appsurface release compose apply", null)]
    [InlineData("appsurface canary poll --help", null)]
    [InlineData("appsurface canary poll pass", null)]
    [InlineData("appsurface canary poll non-pass", null)]
    [InlineData("appsurface coverage run", null)]
    [InlineData("appsurface coverage run msbuild", null)]
    [InlineData("appsurface coverage merge", null)]
    [InlineData("appsurface coverage gate", "passing")]
    [InlineData("appsurface coverage gate patch targets", null)]
    [InlineData("appsurface coverage gate patch-target cleanup", null)]
    public async Task CoverageCliConsumerProofWorkflow_StopsWhenRequiredCommandFails(
        string failedOperationName,
        string? failedTimeoutDescription)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            failOperationName: failedOperationName,
            failTimeoutDescriptionContains: failedTimeoutDescription);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, $"coverage-proof-{Guid.NewGuid():N}"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Equal(failedOperationName, report.Commands.Last().OperationName);
        Assert.Contains(
            failedOperationName == "appsurface canary poll non-pass"
                ? "Expected packaged canary proof"
                : "Expected exit code 0",
            report.FirstFailure,
            StringComparison.Ordinal);
        Assert.Equal(commandRunner.Requests.Count, report.Commands.Count);
        if (failedTimeoutDescription is not null)
        {
            Assert.Contains(failedTimeoutDescription, commandRunner.Requests.Last().TimeoutDescription, StringComparison.Ordinal);
            Assert.DoesNotContain(
                commandRunner.Requests,
                request => request.OperationName == "appsurface coverage gate"
                    && request.TimeoutDescription.Contains("intentionally failing", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_FailsWhenIntentionalGateExitsZero()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(cliArtifactPath, "cli package", Encoding.UTF8);
        var commandRunner = new CoverageProofRecordingCommandRunner(
            PackageVersion,
            createFailingGateReports: true,
            intentionallyFailingGateExitsNonZero: false);
        var workflow = new CoverageCliConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            new CoverageCliConsumerProofRequest(
                _repositoryRoot,
                artifactDirectory,
                PackageVersion,
                CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                "https://api.nuget.org/v3/index.json"),
            CreateCliProofValidationReport(cliArtifactPath),
            CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("Expected a non-zero exit code", report.FirstFailure, StringComparison.Ordinal);
        Assert.False(report.Commands.Last().Succeeded);
        Assert.True(report.Commands.Last().ExpectedNonZeroExitCode);
    }

    [Fact]
    public async Task CoverageCliConsumerProofWorkflow_ThrowsWhenRequestRootPathsAreMissing()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var workflow = new CoverageCliConsumerProofWorkflow(new RecordingExternalCommandRunner([]));
        var missingRepository = CombineSafeChildPath(_repositoryRoot, "missing-repository");
        var missingArtifacts = CombineSafeChildPath(_repositoryRoot, "missing-artifacts");

        var missingRepositoryError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(
                new CoverageCliConsumerProofRequest(
                    missingRepository,
                    artifactDirectory,
                    PackageVersion,
                    CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                    "https://api.nuget.org/v3/index.json"),
                new PackageArtifactValidationReport(PackageVersion, []),
                CancellationToken.None));
        var missingArtifactsError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(
                new CoverageCliConsumerProofRequest(
                    _repositoryRoot,
                    missingArtifacts,
                    PackageVersion,
                    CombineSafeChildPath(artifactDirectory, "coverage-proof"),
                    "https://api.nuget.org/v3/index.json"),
                new PackageArtifactValidationReport(PackageVersion, []),
                CancellationToken.None));

        Assert.Contains("Repository root", missingRepositoryError.Message, StringComparison.Ordinal);
        Assert.Contains("Package artifact directory", missingArtifactsError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CoverageCliConsumerProofWorkflow_SelectsOnlyValidatedCliToolPackage()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var cliArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        File.WriteAllText(cliArtifactPath, "cli package", Encoding.UTF8);

        var selected = CoverageCliConsumerProofWorkflow.SelectCliToolPackage(
            CreateCliProofValidationReport(cliArtifactPath),
            PackageVersion);

        Assert.Equal("ForgeTrust.AppSurface.Cli", selected.PackageId);
        Assert.Equal("appsurface", selected.ToolCommandName);
        Assert.Equal(cliArtifactPath, selected.ArtifactPath);
        Assert.False(string.IsNullOrWhiteSpace(selected.Sha512));
    }

    [Fact]
    public void CoverageCliConsumerProofWorkflow_RejectsInvalidCliPackageSelection()
    {
        var missingPackage = Assert.Throws<PackageIndexException>(
            () => CoverageCliConsumerProofWorkflow.SelectCliToolPackage(
                new PackageArtifactValidationReport(PackageVersion, []),
                PackageVersion));
        var nonTool = Assert.Throws<PackageIndexException>(
            () => CoverageCliConsumerProofWorkflow.SelectCliToolPackage(
                new PackageArtifactValidationReport(
                    PackageVersion,
                    [
                        new PackageArtifactValidationReportEntry(
                            "ForgeTrust.AppSurface.Cli",
                            "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                            PackagePublishDecision.Publish,
                            [])
                    ]),
                PackageVersion));
        var wrongCommand = Assert.Throws<PackageIndexException>(
            () => CoverageCliConsumerProofWorkflow.SelectCliToolPackage(
                new PackageArtifactValidationReport(
                    PackageVersion,
                    [
                        new PackageArtifactValidationReportEntry(
                            "ForgeTrust.AppSurface.Cli",
                            "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                            PackagePublishDecision.Publish,
                            [],
                            "missing.nupkg",
                            IsTool: true,
                            ToolCommandName: "wrong")
                    ]),
                PackageVersion));
        var missingCommand = Assert.Throws<PackageIndexException>(
            () => CoverageCliConsumerProofWorkflow.SelectCliToolPackage(
                new PackageArtifactValidationReport(
                    PackageVersion,
                    [
                        new PackageArtifactValidationReportEntry(
                            "ForgeTrust.AppSurface.Cli",
                            "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                            PackagePublishDecision.Publish,
                            [],
                            "missing.nupkg",
                            IsTool: true,
                            ToolCommandName: "")
                    ]),
                PackageVersion));
        var duplicateEntries = Assert.Throws<PackageIndexException>(
            () => CoverageCliConsumerProofWorkflow.SelectCliToolPackage(
                new PackageArtifactValidationReport(
                    PackageVersion,
                    [
                        new PackageArtifactValidationReportEntry(
                            "ForgeTrust.AppSurface.Cli",
                            "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                            PackagePublishDecision.Publish,
                            [],
                            "missing-a.nupkg",
                            IsTool: true,
                            ToolCommandName: "appsurface"),
                        new PackageArtifactValidationReportEntry(
                            "ForgeTrust.AppSurface.Cli",
                            "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                            PackagePublishDecision.Publish,
                            [],
                            "missing-b.nupkg",
                            IsTool: true,
                            ToolCommandName: "appsurface")
                    ]),
                PackageVersion));
        var missingArtifactPath = Assert.Throws<PackageIndexException>(
            () => CoverageCliConsumerProofWorkflow.SelectCliToolPackage(
                new PackageArtifactValidationReport(
                    PackageVersion,
                    [
                        new PackageArtifactValidationReportEntry(
                            "ForgeTrust.AppSurface.Cli",
                            "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                            PackagePublishDecision.Publish,
                            [],
                            string.Empty,
                            IsTool: true,
                            ToolCommandName: "appsurface")
                    ]),
                PackageVersion));
        var missingArtifact = Assert.Throws<PackageIndexException>(
            () => CoverageCliConsumerProofWorkflow.SelectCliToolPackage(
                new PackageArtifactValidationReport(
                    PackageVersion,
                    [
                        new PackageArtifactValidationReportEntry(
                            "ForgeTrust.AppSurface.Cli",
                            "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                            PackagePublishDecision.Publish,
                            [],
                            "missing.nupkg",
                            IsTool: true,
                            ToolCommandName: "appsurface")
                    ]),
                PackageVersion));
        var wrongVersionArtifactDirectory = CombineSafeChildPath(_repositoryRoot, "wrong-version");
        Directory.CreateDirectory(wrongVersionArtifactDirectory);
        var wrongVersionArtifactPath = CombineSafeChildPath(
            wrongVersionArtifactDirectory,
            "ForgeTrust.AppSurface.Cli.0.0.0-wrong.nupkg");
        File.WriteAllText(wrongVersionArtifactPath, "cli package", Encoding.UTF8);
        var wrongVersion = Assert.Throws<PackageIndexException>(
            () => CoverageCliConsumerProofWorkflow.SelectCliToolPackage(
                CreateCliProofValidationReport(wrongVersionArtifactPath),
                PackageVersion));

        Assert.Contains("requires validated package", missingPackage.Message, StringComparison.Ordinal);
        Assert.Contains(".NET tool", nonTool.Message, StringComparison.Ordinal);
        Assert.Contains("tool command", wrongCommand.Message, StringComparison.Ordinal);
        Assert.Contains("tool command", missingCommand.Message, StringComparison.Ordinal);
        Assert.Contains("multiple validated package rows", duplicateEntries.Message, StringComparison.Ordinal);
        Assert.Contains("artifact path", missingArtifactPath.Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", missingArtifact.Message, StringComparison.Ordinal);
        Assert.Contains("does not match package version", wrongVersion.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageProofWorkDirectory_PrepareDeletesOnlySafeChild()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        var workDirectory = CombineSafeChildPath(artifactDirectory, "coverage-proof");
        var staleFile = CombineSafeChildPath(workDirectory, "stale.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(staleFile)!);
        File.WriteAllText(staleFile, "stale", Encoding.UTF8);

        PackageProofWorkDirectory.Prepare(workDirectory, _repositoryRoot, artifactDirectory);

        Assert.True(Directory.Exists(workDirectory));
        Assert.False(File.Exists(staleFile));
    }

    [Fact]
    public void PackageProofWorkDirectory_PrepareRejectsUnsafeDeletionTargets()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);

        Assert.Throws<PackageIndexException>(
            () => PackageProofWorkDirectory.Prepare(_repositoryRoot, _repositoryRoot, artifactDirectory));
        Assert.Throws<PackageIndexException>(
            () => PackageProofWorkDirectory.Prepare(
                _repositoryRoot + Path.DirectorySeparatorChar,
                _repositoryRoot,
                artifactDirectory));
        Assert.Throws<PackageIndexException>(
            () => PackageProofWorkDirectory.Prepare(artifactDirectory, _repositoryRoot, artifactDirectory));
        Assert.Throws<PackageIndexException>(
            () => PackageProofWorkDirectory.Prepare(
                artifactDirectory + Path.DirectorySeparatorChar,
                _repositoryRoot,
                artifactDirectory));
        Assert.Throws<PackageIndexException>(
            () => PackageProofWorkDirectory.Prepare(Directory.GetParent(_repositoryRoot)!.FullName, _repositoryRoot, artifactDirectory));
        Assert.Throws<PackageIndexException>(
            () => PackageProofWorkDirectory.Prepare(
                Directory.GetParent(_repositoryRoot)!.FullName + Path.DirectorySeparatorChar,
                _repositoryRoot,
                artifactDirectory));
        Assert.Throws<PackageIndexException>(
            () => PackageProofWorkDirectory.Prepare(
                CombineSafeChildPath(_repositoryRoot, ".git"),
                _repositoryRoot,
                artifactDirectory));
        Assert.Throws<PackageIndexException>(
            () => PackageProofWorkDirectory.Prepare(
                CombineSafeChildPath(_repositoryRoot, "non-artifact-proof"),
                _repositoryRoot,
                artifactDirectory));
        Assert.Throws<PackageIndexException>(
            () => PackageProofWorkDirectory.Prepare(
                CombineSafeChildPath(_repositoryRoot, ".git"),
                _repositoryRoot,
                Directory.GetParent(_repositoryRoot)!.FullName));

        var filesystemRoot = Path.GetPathRoot(_repositoryRoot);
        if (!string.IsNullOrWhiteSpace(filesystemRoot))
        {
            Assert.Throws<PackageIndexException>(
                () => PackageProofWorkDirectory.Prepare(filesystemRoot, _repositoryRoot, artifactDirectory));
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            Assert.Throws<PackageIndexException>(
                () => PackageProofWorkDirectory.Prepare(userProfile, _repositoryRoot, artifactDirectory));
        }
    }

    [Fact]
    public void PackageProofWorkDirectory_RequireDisjointRejectsOverlappingProofDirectories()
    {
        var proofDirectory = CombineSafeChildPath(_repositoryRoot, "proof");

        Assert.Throws<PackageIndexException>(
            () => PackageProofWorkDirectory.RequireDisjoint(proofDirectory, proofDirectory));
        Assert.Throws<PackageIndexException>(
            () => PackageProofWorkDirectory.RequireDisjoint(proofDirectory, CombineSafeChildPath(proofDirectory, "docs")));
        Assert.Throws<PackageIndexException>(
            () => PackageProofWorkDirectory.RequireDisjoint(CombineSafeChildPath(proofDirectory, "coverage"), proofDirectory));
        PackageProofWorkDirectory.RequireDisjoint(
            CombineSafeChildPath(proofDirectory, "coverage"),
            CombineSafeChildPath(proofDirectory, "docs"));
    }

    [Fact]
    public void CoverageCliConsumerProofWorkflow_RendersNuGetSourceIsolationConfig()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        var config = CoverageCliConsumerProofWorkflow.RenderMappedNuGetConfig(
            artifactDirectory,
            "https://api.nuget.org/v3/index.json");
        var document = XDocument.Parse(config);
        var localSource = document.Descendants("packageSource")
            .Single(source => string.Equals(source.Attribute("key")?.Value, "local-appsurface", StringComparison.Ordinal));
        var nugetOrgSource = document.Descendants("packageSource")
            .Single(source => string.Equals(source.Attribute("key")?.Value, "nuget-org", StringComparison.Ordinal));

        Assert.Contains(document.Descendants("add"), source => source.Attribute("key")?.Value == "local-appsurface" && source.Attribute("value")?.Value == Path.GetFullPath(artifactDirectory));
        Assert.Contains(localSource.Descendants("package"), package => package.Attribute("pattern")?.Value == "ForgeTrust.AppSurface.*");
        Assert.Contains(localSource.Descendants("package"), package => package.Attribute("pattern")?.Value == "ForgeTrust.RazorWire.*");
        Assert.Contains(nugetOrgSource.Descendants("package"), package => package.Attribute("pattern")?.Value == "*");
    }

    [Fact]
    public void DocsPackageConsumerProofWorkflow_RendersStrictSourceIsolationConfig()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        var config = DocsPackageConsumerProofWorkflow.RenderMappedNuGetConfig(
            artifactDirectory,
            "https://api.nuget.org/v3/index.json",
            ["AngleSharp", "HtmlSanitizer", "AngleSharp.Css"]);
        var document = XDocument.Parse(config);
        var localSource = document.Descendants("packageSource")
            .Single(source => string.Equals(source.Attribute("key")?.Value, "local-appsurface", StringComparison.Ordinal));
        var nugetOrgSource = document.Descendants("packageSource")
            .Single(source => string.Equals(source.Attribute("key")?.Value, "nuget-org", StringComparison.Ordinal));

        Assert.Contains(document.Descendants("add"), source => source.Attribute("key")?.Value == "local-appsurface" && source.Attribute("value")?.Value == Path.GetFullPath(artifactDirectory));
        Assert.Contains(localSource.Descendants("package"), package => package.Attribute("pattern")?.Value == "ForgeTrust.*");
        Assert.Contains(nugetOrgSource.Descendants("package"), package => package.Attribute("pattern")?.Value == "AngleSharp");
        Assert.Contains(nugetOrgSource.Descendants("package"), package => package.Attribute("pattern")?.Value == "AngleSharp.Css");
        Assert.Contains(nugetOrgSource.Descendants("package"), package => package.Attribute("pattern")?.Value == "HtmlSanitizer");
        Assert.DoesNotContain(nugetOrgSource.Descendants("package"), package => package.Attribute("pattern")?.Value == "*");
    }

    [Fact]
    public void DocsPackageConsumerProofWorkflow_RendersEscapedConsumerXmlInputs()
    {
        const string packageVersion = "1&<\"'>";
        var localSource = CombineSafeChildPath(_repositoryRoot, "artifacts&<");
        const string nuGetSource = "https://example.test/v3/index.json?first=one&second=two";

        var project = XDocument.Parse(DocsPackageConsumerProofWorkflow.RenderConsumerProject(packageVersion));
        var config = XDocument.Parse(DocsPackageConsumerProofWorkflow.RenderMappedNuGetConfig(
            localSource,
            nuGetSource,
            ["AngleSharp"]));

        Assert.Equal(
            packageVersion,
            project.Descendants("PackageReference").Single().Attribute("Version")?.Value);
        Assert.Contains(
            config.Descendants("add"),
            source => source.Attribute("key")?.Value == "local-appsurface"
                && source.Attribute("value")?.Value == Path.GetFullPath(localSource));
        Assert.Contains(
            config.Descendants("add"),
            source => source.Attribute("key")?.Value == "nuget-org"
                && source.Attribute("value")?.Value == nuGetSource);
    }

    [Fact]
    public void DocsPackageConsumerProofWorkflow_RejectsEmptyPublicSourceMapping()
    {
        var error = Assert.Throws<ArgumentException>(() => DocsPackageConsumerProofWorkflow.RenderMappedNuGetConfig(
            CombineSafeChildPath(_repositoryRoot, "artifacts"),
            "https://api.nuget.org/v3/index.json",
            []));

        Assert.Contains("third-party", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("AngleSharp.*")]
    [InlineData("AngleSharp..Css")]
    [InlineData("AngleSharp-")]
    public void DocsPackageConsumerProofWorkflow_RejectsPatternPublicSourceMapping(string packageId)
    {
        var error = Assert.Throws<ArgumentException>(() => DocsPackageConsumerProofWorkflow.RenderMappedNuGetConfig(
            CombineSafeChildPath(_repositoryRoot, "artifacts"),
            "https://api.nuget.org/v3/index.json",
            [packageId]));

        Assert.Contains("exact NuGet package id", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DocsPackageConsumerProofWorkflow_SelectDocsPackageRejectsMissingDocsArtifact()
    {
        var report = new PackageArtifactValidationReport(PackageVersion, []);

        var error = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.SelectDocsPackage(report, PackageVersion));

        Assert.Contains("exactly one validated package row", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DocsPackageConsumerProofWorkflow_SelectDocsPackageRejectsDuplicateDocsArtifacts()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var firstArtifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName(DocsPackageConsumerProofWorkflow.DocsPackageId));
        var secondArtifactPath = CombineSafeChildPath(artifactDirectory, "ForgeTrust.AppSurface.Docs.0.0.0-ci.42.copy.nupkg");
        File.WriteAllText(firstArtifactPath, "first", Encoding.UTF8);
        File.WriteAllText(secondArtifactPath, "second", Encoding.UTF8);
        var report = new PackageArtifactValidationReport(
            PackageVersion,
            [
                CreateDocsProofValidationEntry(firstArtifactPath),
                CreateDocsProofValidationEntry(secondArtifactPath)
            ]);

        var error = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.SelectDocsPackage(report, PackageVersion));

        Assert.Contains("found 2", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DocsPackageConsumerProofWorkflow_SelectDocsPackageRejectsMissingArtifactFile()
    {
        var missingArtifactPath = CombineSafeChildPath(_repositoryRoot, CreatePackageFileName(DocsPackageConsumerProofWorkflow.DocsPackageId));
        var report = new PackageArtifactValidationReport(PackageVersion, [CreateDocsProofValidationEntry(missingArtifactPath)]);

        var error = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.SelectDocsPackage(report, PackageVersion));

        Assert.Contains("requires an existing validated artifact", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DocsPackageConsumerProofWorkflow_SelectDocsPackageRejectsWhitespaceArtifactPath()
    {
        var report = new PackageArtifactValidationReport(
            PackageVersion,
            [CreateDocsProofValidationEntry(" ")]);

        var error = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.SelectDocsPackage(report, PackageVersion));

        Assert.Contains("requires an existing validated artifact", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DocsPackageConsumerProofWorkflow_SelectDocsPackageRejectsMismatchedArtifactFileName()
    {
        var artifactPath = CombineSafeChildPath(_repositoryRoot, "wrong-docs-package.nupkg");
        File.WriteAllText(artifactPath, "docs package", Encoding.UTF8);
        var report = new PackageArtifactValidationReport(PackageVersion, [CreateDocsProofValidationEntry(artifactPath)]);

        var error = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.SelectDocsPackage(report, PackageVersion));

        Assert.Contains("does not match package version", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsPackageConsumerProofWorkflow_ReportsFailuresBeforeConsumerRestore()
    {
        var (request, validationReport) = await CreateDocsProofFixtureAsync("docs-proof-early-failure");
        var workflow = new DocsPackageConsumerProofWorkflow(new DocsProofRecordingCommandRunner(PackageVersion));

        var missingArtifact = await workflow.RunAsync(
            request,
            new PackageArtifactValidationReport(PackageVersion, []),
            CancellationToken.None);
        var unsafeWorkspace = await workflow.RunAsync(
            request with { WorkDirectory = _repositoryRoot },
            validationReport,
            CancellationToken.None);
        var incompleteClosure = await workflow.RunAsync(
            request with { WorkDirectory = CombineSafeChildPath(request.ArtifactsDirectory, "docs-proof-incomplete-closure") },
            validationReport with { Entries = [validationReport.Entries[0]] },
            CancellationToken.None);

        Assert.False(missingArtifact.Succeeded);
        Assert.Contains("exactly one validated package row", missingArtifact.FirstFailure, StringComparison.Ordinal);
        Assert.Null(missingArtifact.SelectedArtifact);
        Assert.False(unsafeWorkspace.Succeeded);
        Assert.Contains("not a safe deletion target", unsafeWorkspace.FirstFailure, StringComparison.Ordinal);
        Assert.NotNull(unsafeWorkspace.SelectedArtifact);
        Assert.False(incompleteClosure.Succeeded);
        Assert.Contains("requires validated first-party dependency", incompleteClosure.FirstFailure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsPackageConsumerProofWorkflow_RejectsMissingRepositoryAndArtifactDirectories()
    {
        var (request, validationReport) = await CreateDocsProofFixtureAsync("docs-proof-missing-input-directory");
        var workflow = new DocsPackageConsumerProofWorkflow(new DocsProofRecordingCommandRunner(PackageVersion));
        var missingRepository = CombineSafeChildPath(_repositoryRoot, "missing-repository");
        var missingArtifacts = CombineSafeChildPath(_repositoryRoot, "missing-artifacts");

        var repositoryError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(request with { RepositoryRoot = missingRepository }, validationReport, CancellationToken.None));
        var artifactsError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(request with { ArtifactsDirectory = missingArtifacts }, validationReport, CancellationToken.None));

        Assert.Contains("Repository root", repositoryError.Message, StringComparison.Ordinal);
        Assert.Contains("Package artifact directory", artifactsError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}", "has no dependency graph")]
    [InlineData("{ not valid json", "could not parse lock file")]
    [InlineData("{ \"dependencies\": [] }", "has no dependency graph")]
    [InlineData("{ \"dependencies\": { \"net10.0\": [] } }", "malformed framework")]
    [InlineData("{ \"dependencies\": { \"net10.0\": { \"AngleSharp\": [] } } }", "malformed dependency")]
    [InlineData("{ \"dependencies\": { \"net10.0\": { \"*\": { \"type\": \"Direct\" } } } }", "invalid third-party package id")]
    public async Task DocsPackageConsumerProofWorkflow_ReadThirdPartyPackageIdsFromLockFileRejectsInvalidLockFile(
        string content,
        string expectedMessage)
    {
        var lockFilePath = CombineSafeChildPath(_repositoryRoot, "packages.lock.json");
        await File.WriteAllTextAsync(lockFilePath, content, Encoding.UTF8);

        var error = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.ReadThirdPartyPackageIdsFromLockFile(lockFilePath));

        Assert.Contains(expectedMessage, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DocsPackageConsumerProofWorkflow_ReadThirdPartyPackageIdsFromLockFileRejectsMissingLockFile()
    {
        var lockFilePath = CombineSafeChildPath(_repositoryRoot, "missing.packages.lock.json");

        var error = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.ReadThirdPartyPackageIdsFromLockFile(lockFilePath));

        Assert.Contains("requires committed lock file", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsPackageConsumerProofWorkflow_ReadPackedDocsThirdPartyPackageIdsTraversesCyclesAndFiltersProjectEntries()
    {
        await WriteFileAsync(
            "Web/ForgeTrust.AppSurface.Docs/packages.lock.json",
            """
            {
              "dependencies": {
                "net10.0": {
                  "AngleSharp": { "type": "Direct" },
                  "ForgeTrust.AppSurface.Core": { "type": "Project" },
                  "Local.Project": { "type": "Project" }
                }
              }
            }
            """);
        await WriteFileAsync(
            "ForgeTrust.AppSurface.Core/packages.lock.json",
            """
            {
              "dependencies": {
                "net10.0": {
                  "HtmlSanitizer": { "type": "Transitive" },
                  "ForgeTrust.AppSurface.Docs": { "type": "Project" }
                },
                "netstandard2.0": {}
              }
            }
            """);
        var report = new PackageArtifactValidationReport(
            PackageVersion,
            [
                new PackageArtifactValidationReportEntry(
                    DocsPackageConsumerProofWorkflow.DocsPackageId,
                    "Web/ForgeTrust.AppSurface.Docs/ForgeTrust.AppSurface.Docs.csproj",
                    PackagePublishDecision.Publish,
                    ["ForgeTrust.AppSurface.Core"]),
                new PackageArtifactValidationReportEntry(
                    "ForgeTrust.AppSurface.Core",
                    "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                    PackagePublishDecision.Publish,
                    [DocsPackageConsumerProofWorkflow.DocsPackageId])
            ]);

        var packages = DocsPackageConsumerProofWorkflow.ReadPackedDocsThirdPartyPackageIds(_repositoryRoot, report);

        Assert.Equal(["AngleSharp", "HtmlSanitizer"], packages);
    }

    [Fact]
    public async Task DocsPackageConsumerProofWorkflow_ReadPackedDocsThirdPartyPackageIdsRejectsInvalidClosureEntries()
    {
        await WriteFileAsync(
            "Web/ForgeTrust.AppSurface.Docs/packages.lock.json",
            """
            { "dependencies": { "net10.0": { "AngleSharp": { "type": "Direct" } } } }
            """);
        var missingDependencyReport = new PackageArtifactValidationReport(
            PackageVersion,
            [new PackageArtifactValidationReportEntry(
                DocsPackageConsumerProofWorkflow.DocsPackageId,
                "Web/ForgeTrust.AppSurface.Docs/ForgeTrust.AppSurface.Docs.csproj",
                PackagePublishDecision.Publish,
                ["ForgeTrust.AppSurface.Missing"])]);
        var noDirectoryReport = new PackageArtifactValidationReport(
            PackageVersion,
            [new PackageArtifactValidationReportEntry(
                DocsPackageConsumerProofWorkflow.DocsPackageId,
                "Docs.csproj",
                PackagePublishDecision.Publish,
                [])]);

        var missingDependency = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.ReadPackedDocsThirdPartyPackageIds(_repositoryRoot, missingDependencyReport));
        var noDirectory = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.ReadPackedDocsThirdPartyPackageIds(_repositoryRoot, noDirectoryReport));

        Assert.Contains("requires validated first-party dependency", missingDependency.Message, StringComparison.Ordinal);
        Assert.Contains("cannot locate the project directory", noDirectory.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DocsPackageConsumerProofWorkflow_VerifiesExactResolvedStableGraph()
    {
        var proofDirectory = CombineSafeChildPath(_repositoryRoot, "docs-proof-graph");
        Directory.CreateDirectory(proofDirectory);
        var assetsPath = CombineSafeChildPath(proofDirectory, "project.assets.json");
        var lockPath = CombineSafeChildPath(proofDirectory, "packages.lock.json");
        File.WriteAllText(
            assetsPath,
            $$"""
            {
              "libraries": {
                "ForgeTrust.AppSurface.Docs/{{PackageVersion}}": { "type": "package" },
                "AngleSharp/1.11.3": { "type": "package" },
                "AngleSharp.Css/1.6.1": { "type": "package" },
                "HtmlSanitizer/11.0.103": { "type": "package" }
              },
              "targets": {
                "net10.0": {
                  "ForgeTrust.AppSurface.Docs/{{PackageVersion}}": {
                    "type": "package",
                    "dependencies": {
                      "AngleSharp": "[1.11.3]",
                      "AngleSharp.Css": "[1.6.1]",
                      "HtmlSanitizer": "[11.0.103]",
                      "Markdig": "[1.2.0]"
                    }
                  }
                }
              }
            }
            """,
            Encoding.UTF8);
        File.WriteAllText(
            lockPath,
            $$"""
            {
              "version": 2,
              "dependencies": {
                "net10.0": {
                  "ForgeTrust.AppSurface.Docs": {
                    "type": "Direct",
                    "resolved": "{{PackageVersion}}",
                    "dependencies": {
                      "AngleSharp": "[1.11.3]",
                      "AngleSharp.Css": "[1.6.1]",
                      "HtmlSanitizer": "[11.0.103]",
                      "Markdig": "[1.2.0]"
                    }
                  }
                }
              }
            }
            """,
            Encoding.UTF8);

        var verification = DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion);

        Assert.Equal(4, verification.ResolvedPackages.Count);
        Assert.Contains(verification.ResolvedPackages, package => package.Id == "AngleSharp" && package.Version == "1.11.3");
        Assert.Contains(verification.ResolvedPackages, package => package.Id == "AngleSharp.Css" && package.Version == "1.6.1");
        Assert.Contains(verification.ResolvedPackages, package => package.Id == "HtmlSanitizer" && package.Version == "11.0.103");
    }

    [Fact]
    public void DocsPackageConsumerProofWorkflow_RejectsWrongResolvedStableGraph()
    {
        var proofDirectory = CombineSafeChildPath(_repositoryRoot, "docs-proof-invalid-graph");
        Directory.CreateDirectory(proofDirectory);
        var assetsPath = CombineSafeChildPath(proofDirectory, "project.assets.json");
        var lockPath = CombineSafeChildPath(proofDirectory, "packages.lock.json");
        File.WriteAllText(
            assetsPath,
            $$"""
            {
              "libraries": {
                "ForgeTrust.AppSurface.Docs/{{PackageVersion}}": { "type": "package" },
                "AngleSharp/1.11.3": { "type": "package" },
                "AngleSharp.Css/1.6.1": { "type": "package" },
                "HtmlSanitizer/9.1.949-beta": { "type": "package" }
              },
              "targets": {
                "net10.0": {
                  "ForgeTrust.AppSurface.Docs/{{PackageVersion}}": {
                    "type": "package",
                    "dependencies": {
                      "AngleSharp": "[1.11.3]",
                      "AngleSharp.Css": "[1.6.1]",
                      "HtmlSanitizer": "[9.1.949-beta]"
                    }
                  }
                }
              }
            }
            """,
            Encoding.UTF8);
        File.WriteAllText(
            lockPath,
            $$"""
            {
              "version": 2,
              "dependencies": {
                "net10.0": {
                  "ForgeTrust.AppSurface.Docs": {
                    "type": "Direct",
                    "resolved": "{{PackageVersion}}",
                    "dependencies": {
                      "AngleSharp": "[1.11.3]",
                      "AngleSharp.Css": "[1.6.1]",
                      "HtmlSanitizer": "[9.1.949-beta]"
                    }
                  }
                }
              }
            }
            """,
            Encoding.UTF8);

        var error = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        Assert.Contains("exact stable parser and sanitizer dependency edges", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DocsPackageConsumerProofWorkflow_RejectsMissingAndMalformedConsumerGraphEvidence()
    {
        var proofDirectory = CombineSafeChildPath(_repositoryRoot, "docs-proof-malformed-graph");
        Directory.CreateDirectory(proofDirectory);
        var assetsPath = CombineSafeChildPath(proofDirectory, "project.assets.json");
        var lockPath = CombineSafeChildPath(proofDirectory, "packages.lock.json");
        File.WriteAllText(lockPath, "{}", Encoding.UTF8);

        var missingAssets = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(assetsPath, "{}", Encoding.UTF8);
        File.Delete(lockPath);
        var missingLock = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(lockPath, "{ not-json", Encoding.UTF8);
        var malformedLock = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(lockPath, "{}", Encoding.UTF8);
        var missingLockGraph = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(lockPath, ValidDocsConsumerLockJson(), Encoding.UTF8);
        File.WriteAllText(assetsPath, "{ not-json", Encoding.UTF8);
        var malformedAssets = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(assetsPath, "{}", Encoding.UTF8);
        var missingLibraries = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(assetsPath, ValidDocsConsumerAssetsJson(includeTargets: false), Encoding.UTF8);
        var missingTargets = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(
            assetsPath,
            ValidDocsConsumerAssetsJson().Replace(
                "\"AngleSharp/1.11.3\": { \"type\": \"package\" }",
                "\"AngleSharp/1.11.3\": { \"type\": \"project\" }",
                StringComparison.Ordinal),
            Encoding.UTF8);
        var wrongLibraryType = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(
            assetsPath,
            ValidDocsConsumerAssetsJson().Replace(
                "\"AngleSharp/1.11.3\": { \"type\": \"package\" }",
                "\"AngleSharp/1.11.3\": { \"type\": 1 }",
                StringComparison.Ordinal),
            Encoding.UTF8);
        var nonStringLibraryType = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(
            lockPath,
            ValidDocsConsumerLockJson().Replace(
                $"\"resolved\": \"{PackageVersion}\"",
                "\"resolved\": 1",
                StringComparison.Ordinal),
            Encoding.UTF8);
        File.WriteAllText(assetsPath, ValidDocsConsumerAssetsJson(), Encoding.UTF8);
        var nonStringLockResolved = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(
            lockPath,
            ValidDocsConsumerLockJson().Replace(
                "\"type\": \"Direct\"",
                "\"type\": 1",
                StringComparison.Ordinal),
            Encoding.UTF8);
        var nonStringLockType = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(lockPath, ValidDocsConsumerLockJson(), Encoding.UTF8);
        File.WriteAllText(
            assetsPath,
            ValidDocsConsumerAssetsJson().Replace(
                "\"type\": \"package\",",
                "\"type\": 1,",
                StringComparison.Ordinal),
            Encoding.UTF8);
        var nonStringAssetsTargetType = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(
            lockPath,
            """
            { "dependencies": { "net10.0": [] } }
            """,
            Encoding.UTF8);
        var nonObjectLockFramework = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(lockPath, ValidDocsConsumerLockJson(), Encoding.UTF8);
        File.WriteAllText(
            assetsPath,
            $$"""
            {
              "libraries": {
                "ForgeTrust.AppSurface.Docs/{{PackageVersion}}": { "type": "package" },
                "AngleSharp/1.11.3": { "type": "package" },
                "AngleSharp.Css/1.6.1": { "type": "package" },
                "HtmlSanitizer/11.0.103": { "type": "package" }
              },
              "targets": { "net10.0": [] }
            }
            """,
            Encoding.UTF8);
        var nonObjectAssetsTarget = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        File.WriteAllText(
            lockPath,
            $$"""
            {
              "dependencies": {
                "net10.0": {
                  "ForgeTrust.AppSurface.Docs": {
                    "type": "Direct",
                    "resolved": "{{PackageVersion}}",
                    "dependencies": []
                  }
                }
              }
            }
            """,
            Encoding.UTF8);
        File.WriteAllText(assetsPath, ValidDocsConsumerAssetsJson(), Encoding.UTF8);
        var nonObjectLockDependencies = Assert.Throws<PackageIndexException>(
            () => DocsPackageConsumerProofWorkflow.VerifyConsumerGraph(assetsPath, lockPath, PackageVersion));

        Assert.Contains("expected assets file", missingAssets.Message, StringComparison.Ordinal);
        Assert.Contains("expected lock file", missingLock.Message, StringComparison.Ordinal);
        Assert.Contains("could not parse lock file", malformedLock.Message, StringComparison.Ordinal);
        Assert.Contains("does not resolve", missingLockGraph.Message, StringComparison.Ordinal);
        Assert.Contains("could not parse assets file", malformedAssets.Message, StringComparison.Ordinal);
        Assert.Contains("has no libraries graph", missingLibraries.Message, StringComparison.Ordinal);
        Assert.Contains("exact stable parser and sanitizer dependency edges", missingTargets.Message, StringComparison.Ordinal);
        Assert.Contains("does not resolve 'AngleSharp/1.11.3' as a package", wrongLibraryType.Message, StringComparison.Ordinal);
        Assert.Contains("does not resolve 'AngleSharp/1.11.3' as a package", nonStringLibraryType.Message, StringComparison.Ordinal);
        Assert.Contains("exact stable parser and sanitizer dependency edges", nonStringLockResolved.Message, StringComparison.Ordinal);
        Assert.Contains("exact stable parser and sanitizer dependency edges", nonStringLockType.Message, StringComparison.Ordinal);
        Assert.Contains("exact stable parser and sanitizer dependency edges", nonStringAssetsTargetType.Message, StringComparison.Ordinal);
        Assert.Contains("exact stable parser and sanitizer dependency edges", nonObjectLockFramework.Message, StringComparison.Ordinal);
        Assert.Contains("exact stable parser and sanitizer dependency edges", nonObjectAssetsTarget.Message, StringComparison.Ordinal);
        Assert.Contains("exact stable parser and sanitizer dependency edges", nonObjectLockDependencies.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocsPackageConsumerProofWorkflow_ReportsRestoreAndGraphEvidence()
    {
        var (request, validationReport) = await CreateDocsProofFixtureAsync("docs-proof");
        var commandRunner = new DocsProofRecordingCommandRunner(PackageVersion);
        var workflow = new DocsPackageConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(
            request,
            validationReport,
            CancellationToken.None);

        Assert.True(report.Succeeded, report.FirstFailure);
        Assert.Equal(["dotnet restore consumer", "dotnet restore consumer --locked-mode"], report.Commands.Select(command => command.OperationName));
        Assert.NotNull(report.GraphVerification);
        Assert.Equal(2, commandRunner.Requests.Count);
        var consumerDirectory = Path.GetDirectoryName(report.ConsumerProjectPath)!;
        Assert.Equal("<Project />\n", await File.ReadAllTextAsync(Path.Join(consumerDirectory, "Directory.Build.props")));
        Assert.Equal("<Project />\n", await File.ReadAllTextAsync(Path.Join(consumerDirectory, "Directory.Build.targets")));
        Assert.All(commandRunner.Requests, request =>
        {
            Assert.Equal("dotnet", request.FileName);
            Assert.Equal(report.ConsumerProjectPath, request.Arguments[1]);
            Assert.Contains("--configfile", request.Arguments);
            Assert.Contains(report.NuGetConfigPath, request.Arguments);
            Assert.Equal(Path.GetDirectoryName(report.ConsumerProjectPath), request.WorkingDirectory);
            Assert.Equal("true", request.Environment!["CI"]);
            Assert.Equal("1", request.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"]);
            Assert.NotNull(request.Environment["NUGET_PACKAGES"]);
            Assert.NotNull(request.Environment["DOTNET_CLI_HOME"]);
        });
        Assert.Contains("--force-evaluate", commandRunner.Requests[0].Arguments);
        Assert.Contains("--locked-mode", commandRunner.Requests[1].Arguments);
        Assert.True(commandRunner.LockedRestoreObservedGeneratedGraph);
        var proofEnvironment = commandRunner.Requests[0].Environment!;
        var cacheDirectory = Path.GetDirectoryName(Assert.IsType<string>(proofEnvironment["NUGET_PACKAGES"]))!;
        var dotNetHomeDirectory = Path.GetDirectoryName(Assert.IsType<string>(proofEnvironment["DOTNET_CLI_HOME"]))!;
        Assert.False(cacheDirectory.StartsWith(report.WorkDirectory, PackageIndexGenerator.RepositoryPathComparison));
        Assert.False(dotNetHomeDirectory.StartsWith(report.WorkDirectory, PackageIndexGenerator.RepositoryPathComparison));
        Assert.False(Directory.Exists(cacheDirectory));
        Assert.False(Directory.Exists(dotNetHomeDirectory));
        Assert.Contains("Microsoft.Extensions.Options", report.ThirdPartyPackageIds);
        var markdown = DocsPackageConsumerProofReportRenderer.RenderMarkdown(report);
        Assert.Contains("Docs package consumer proof", markdown, StringComparison.Ordinal);
        Assert.Contains("HtmlSanitizer", markdown, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("dotnet restore consumer", 1)]
    [InlineData("dotnet restore consumer --locked-mode", 2)]
    public async Task DocsPackageConsumerProofWorkflow_RecordsAndCleansUpAfterRestoreFailure(
        string failingOperationName,
        int expectedCommandCount)
    {
        var (request, validationReport) = await CreateDocsProofFixtureAsync("docs-proof-failure");
        var commandRunner = new DocsProofRecordingCommandRunner(PackageVersion, failingOperationName);
        var workflow = new DocsPackageConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(request, validationReport, CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Equal(expectedCommandCount, report.Commands.Count);
        Assert.Equal(failingOperationName, report.Commands[^1].OperationName);
        Assert.Equal("Expected exit code 0, got 1.", report.FirstFailure);
        Assert.Equal(expectedCommandCount, commandRunner.Requests.Count);
        var environment = commandRunner.Requests[0].Environment
            ?? throw new InvalidOperationException("Expected the Docs proof runner to isolate its environment.");
        var cacheDirectory = Path.GetDirectoryName(Assert.IsType<string>(environment["NUGET_PACKAGES"]))!;
        var dotNetHomeDirectory = Path.GetDirectoryName(Assert.IsType<string>(environment["DOTNET_CLI_HOME"]))!;
        Assert.False(Directory.Exists(cacheDirectory));
        Assert.False(Directory.Exists(dotNetHomeDirectory));
    }

    [Fact]
    public async Task DocsPackageConsumerProofWorkflow_ReportsGeneratedGraphFailureAfterLockedRestore()
    {
        var (request, validationReport) = await CreateDocsProofFixtureAsync("docs-proof-graph-failure");
        var commandRunner = new DocsProofRecordingCommandRunner(PackageVersion, corruptAssetsBeforeLockedRestore: true);
        var workflow = new DocsPackageConsumerProofWorkflow(commandRunner);

        var report = await workflow.RunAsync(request, validationReport, CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Equal(2, report.Commands.Count);
        Assert.Null(report.GraphVerification);
        Assert.Contains("has no libraries graph", report.FirstFailure, StringComparison.Ordinal);
    }

    [Fact]
    public void DocsPackageConsumerProofReportRenderer_RendersOptionalFailureEvidence()
    {
        var report = new DocsPackageConsumerProofReport(
            PackageVersion,
            "/tmp/work",
            "https://api.nuget.org/v3/index.json",
            new DocsPackageConsumerProofSelectedArtifact("ForgeTrust.AppSurface.Docs", "Docs.csproj", "/tmp/docs.nupkg", "sha512"),
            "/tmp/NuGet.config",
            "/tmp/Docs.ConsumerProof.csproj",
            "/tmp/packages.lock.json",
            "/tmp/project.assets.json",
            ["AngleSharp", "HtmlSanitizer"],
            "/tmp/logs",
            [new DocsPackageConsumerProofCommandResult("restore `consumer`", "dotnet", ["restore"], "/tmp", 1, false, "exit", TimeSpan.Zero, "/tmp/out", "/tmp/err", string.Empty, "failed")],
            new DocsPackageConsumerGraphVerification("/tmp/project.assets.json", "/tmp/packages.lock.json", [new DocsPackageConsumerProofResolvedPackage("AngleSharp", "1.11.3")]),
            "first `failure`",
            "dotnet run -- verify-packages");

        var markdown = DocsPackageConsumerProofReportRenderer.RenderMarkdown(report);

        Assert.Contains("Status: `failed`", markdown, StringComparison.Ordinal);
        Assert.Contains("First failure: `first 'failure'`", markdown, StringComparison.Ordinal);
        Assert.Contains("Consumer NuGet config: `/tmp/NuGet.config`", markdown, StringComparison.Ordinal);
        Assert.Contains("Allowed public package ids: `AngleSharp, HtmlSanitizer`", markdown, StringComparison.Ordinal);
        Assert.Contains("| `AngleSharp` | `1.11.3` |", markdown, StringComparison.Ordinal);
        Assert.Contains("| `restore 'consumer'` | 1 | `failed` |", markdown, StringComparison.Ordinal);
        Assert.Contains("Command logs: `/tmp/logs`", markdown, StringComparison.Ordinal);
        Assert.Contains("```bash", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void CoverageCliConsumerProofReportRenderer_RendersSuccessAndFailureSections()
    {
        var selected = new CoverageCliConsumerProofSelectedArtifact(
            "ForgeTrust.AppSurface.Cli",
            "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
            "/tmp/ForgeTrust.AppSurface.Cli.nupkg",
            "appsurface",
            "abc123");
        var command = new CoverageCliConsumerProofCommandResult(
            "appsurface coverage gate",
            "appsurface",
            ["coverage", "gate"],
            "/tmp/work",
            1,
            ExpectedNonZeroExitCode: true,
            Succeeded: true,
            FailureReason: string.Empty,
            TimeSpan.FromMilliseconds(12),
            "/tmp/stdout.log",
            "/tmp/stderr.log",
            "ASCOV020 Coverage gate failed.",
            string.Empty);
        var success = new CoverageCliConsumerProofReport(
            PackageVersion,
            "/tmp/work",
            "https://api.nuget.org/v3/index.json",
            selected,
            "/tmp/tool.config",
            "/tmp/fixture.config",
            "/tmp/logs",
            [command],
            [new CoverageCliConsumerProofArtifactCheck("failing gate JSON report", "/tmp/coverage-gate.json", Exists: true)],
            string.Empty,
            "dotnet run -- verify-packages",
            CreatePassedSemanticProof());
        var failure = success with
        {
            FirstFailure = "missing artifact",
            Artifacts = [new CoverageCliConsumerProofArtifactCheck("coverage merge Cobertura", "/tmp/coverage.cobertura.xml", Exists: false)]
        };

        var successMarkdown = CoverageCliConsumerProofReportRenderer.RenderMarkdown(success);
        var failureMarkdown = CoverageCliConsumerProofReportRenderer.RenderMarkdown(failure);

        Assert.Contains("Status: `passed`", successMarkdown, StringComparison.Ordinal);
        Assert.Contains("Selected artifact SHA-512: `abc123`", successMarkdown, StringComparison.Ordinal);
        Assert.Contains("ASCOV020 Coverage gate failed.", successMarkdown, StringComparison.Ordinal);
        Assert.Contains("Status: `failed`", failureMarkdown, StringComparison.Ordinal);
        Assert.Contains("## Missing artifacts", failureMarkdown, StringComparison.Ordinal);
    }

    [Fact]
    public void CoverageCliConsumerProofReportRenderer_RendersEmptyOptionalSections()
    {
        var report = new CoverageCliConsumerProofReport(
            PackageVersion,
            "/tmp/work",
            "https://api.nuget.org/v3/index.json",
            SelectedArtifact: null,
            ToolNuGetConfigPath: string.Empty,
            FixtureNuGetConfigPath: string.Empty,
            LogsDirectory: string.Empty,
            Commands:
            [
                new CoverageCliConsumerProofCommandResult(
                    "dotnet new sln",
                    "dotnet",
                    ["new", "sln"],
                    "/tmp/work",
                    1,
                    ExpectedNonZeroExitCode: false,
                    Succeeded: false,
                    "Expected exit code 0, got 1.",
                    TimeSpan.Zero,
                    "/tmp/stdout.log",
                    "/tmp/stderr.log",
                    string.Empty,
                    "template failed")
            ],
            Artifacts: [],
            FirstFailure: string.Empty,
            ReproduceCommand: string.Empty);

        var markdown = CoverageCliConsumerProofReportRenderer.RenderMarkdown(report);

        Assert.Contains("Status: `failed`", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("Selected artifact:", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("Reproduce:", markdown, StringComparison.Ordinal);
        Assert.Contains("No artifact checks ran.", markdown, StringComparison.Ordinal);
        Assert.Contains("stderr:", markdown, StringComparison.Ordinal);
        Assert.Contains("template failed", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void CoverageCliConsumerProofEvidenceRenderer_RendersOutcomesAndRepresentativeFailureCodes()
    {
        var semanticProof = new CoverageCliConsumerProofSemanticProof(
            null,
            new CoverageCliConsumerProofSemanticOutcome(
                "passed",
                "/tmp/work/consumer/TestResults/coverage-merged/projects/Smoke.Tests-123/coverage.cobertura.xml",
                "raw-sha",
                ["raw invariant"],
                null),
            new CoverageCliConsumerProofSemanticOutcome(
                "passed",
                "/tmp/work/consumer/TestResults/coverage-fan-in/coverage.cobertura.xml",
                null,
                ["merged invariant"],
                null),
            [
                new CoverageCliConsumerProofFailure(
                    "CPV011",
                    "raw-to-merged",
                    "copy failed",
                    "repair the fan-in input",
                    "coverage-shards/Smoke.Tests/coverage.cobertura.xml"),
                new CoverageCliConsumerProofFailure(
                    "CPV003",
                    "merged",
                    "merged artifact missing",
                    "rerun merge",
                    "coverage-fan-in/coverage.cobertura.xml")
            ]);
        var report = new CoverageCliConsumerProofReport(
            PackageVersion,
            "/tmp/work",
            "https://api.nuget.org/v3/index.json",
            null,
            string.Empty,
            string.Empty,
            string.Empty,
            [],
            [],
            "copy failed",
            string.Empty,
            semanticProof);

        using var document = JsonDocument.Parse(CoverageCliConsumerProofEvidenceRenderer.RenderJson(report));
        var root = document.RootElement;

        Assert.Equal("failed", root.GetProperty("verdict").GetString());
        Assert.Equal("passed", root.GetProperty("raw").GetProperty("outcome").GetString());
        Assert.Equal("passed", root.GetProperty("merged").GetProperty("outcome").GetString());
        Assert.Equal(
            ["CPV011", "CPV003"],
            root.GetProperty("failures").EnumerateArray().Select(failure => failure.GetProperty("code").GetString()!).ToArray());
    }

    [Fact]
    public async Task PackageArtifactManifestReader_RejectsArtifactFileNamesWithDirectorySegments()
    {
        var manifestPath = CombineSafeChildPath(_repositoryRoot, "manifest.json");
        await File.WriteAllTextAsync(
            manifestPath,
            $$"""
            {
              "schema_version": 1,
              "package_version": "{{PackageVersion}}",
              "generated_at_utc": "2026-05-12T00:00:00Z",
              "entries": [
                {
                  "package_id": "ForgeTrust.AppSurface.Web",
                  "project_path": "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                  "decision": "publish",
                  "artifact_file_name": "../ForgeTrust.AppSurface.Web.{{PackageVersion}}.nupkg",
                  "sha512": "abc",
                  "is_tool": false
                }
              ]
            }
            """,
            Encoding.UTF8);

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => new PackageArtifactManifestReader().ReadAsync(manifestPath, CancellationToken.None));

        Assert.Contains("without directory segments", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PackageArtifactManifestReader_RejectsToolEntryWithoutToolCommandName()
    {
        var manifestPath = CombineSafeChildPath(_repositoryRoot, "manifest.json");
        await File.WriteAllTextAsync(
            manifestPath,
            $$"""
            {
              "schema_version": 1,
              "package_version": "{{PackageVersion}}",
              "generated_at_utc": "2026-05-12T00:00:00Z",
              "entries": [
                {
                  "package_id": "ForgeTrust.AppSurface.Cli",
                  "project_path": "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                  "decision": "publish",
                  "artifact_file_name": "ForgeTrust.AppSurface.Cli.{{PackageVersion}}.nupkg",
                  "sha512": "abc",
                  "is_tool": true
                }
              ]
            }
            """,
            Encoding.UTF8);

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => new PackageArtifactManifestReader().ReadAsync(manifestPath, CancellationToken.None));

        Assert.Contains("tool_command_name", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackageArtifactManifestReader_RejectsToolCommandNameOnNonToolEntry()
    {
        var manifestPath = CombineSafeChildPath(_repositoryRoot, "manifest.json");
        await File.WriteAllTextAsync(
            manifestPath,
            $$"""
            {
              "schema_version": 1,
              "package_version": "{{PackageVersion}}",
              "generated_at_utc": "2026-05-12T00:00:00Z",
              "entries": [
                {
                  "package_id": "ForgeTrust.AppSurface.Web",
                  "project_path": "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                  "decision": "publish",
                  "artifact_file_name": "ForgeTrust.AppSurface.Web.{{PackageVersion}}.nupkg",
                  "sha512": "abc",
                  "is_tool": false,
                  "tool_command_name": "appsurface"
                }
              ]
            }
            """,
            Encoding.UTF8);

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => new PackageArtifactManifestReader().ReadAsync(manifestPath, CancellationToken.None));

        Assert.Contains("not marked as a tool", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../appsurface")]
    [InlineData("con")]
    [InlineData("con.txt")]
    public async Task PackageArtifactManifestReader_RejectsInvalidToolCommandName(string toolCommandName)
    {
        var manifestPath = CombineSafeChildPath(_repositoryRoot, "manifest.json");
        await File.WriteAllTextAsync(
            manifestPath,
            $$"""
            {
              "schema_version": 1,
              "package_version": "{{PackageVersion}}",
              "generated_at_utc": "2026-05-12T00:00:00Z",
              "entries": [
                {
                  "package_id": "ForgeTrust.AppSurface.Cli",
                  "project_path": "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                  "decision": "publish",
                  "artifact_file_name": "ForgeTrust.AppSurface.Cli.{{PackageVersion}}.nupkg",
                  "sha512": "abc",
                  "is_tool": true,
                  "tool_command_name": "{{toolCommandName}}"
                }
              ]
            }
            """,
            Encoding.UTF8);

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => new PackageArtifactManifestReader().ReadAsync(manifestPath, CancellationToken.None));

        Assert.Contains("tool_command_name", error.Message, StringComparison.Ordinal);
        Assert.Contains("invalid", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PackageArtifactManifestReader_AppliesVersionPolicy()
    {
        var stableManifestPath = CombineSafeChildPath(_repositoryRoot, "stable-manifest.json");
        await WriteManifestAsync(stableManifestPath, "0.1.0");
        var prereleaseManifestPath = CombineSafeChildPath(_repositoryRoot, "prerelease-manifest.json");
        await WriteManifestAsync(prereleaseManifestPath, PackageVersion);
        var buildMetadataManifestPath = CombineSafeChildPath(_repositoryRoot, "build-manifest.json");
        await WriteManifestAsync(buildMetadataManifestPath, "0.1.0+sha");

        var stableManifest = await new PackageArtifactManifestReader().ReadAsync(stableManifestPath, CancellationToken.None);
        var prereleaseManifest = await new PackageArtifactManifestReader().ReadAsync(prereleaseManifestPath, CancellationToken.None);
        var stablePolicyError = await Assert.ThrowsAsync<PackageIndexException>(
            () => new PackageArtifactManifestReader(PackageVersionPolicy.StableOnly).ReadAsync(prereleaseManifestPath, CancellationToken.None));
        var prereleasePolicyError = await Assert.ThrowsAsync<PackageIndexException>(
            () => new PackageArtifactManifestReader(PackageVersionPolicy.PrereleaseOnly).ReadAsync(stableManifestPath, CancellationToken.None));
        var buildMetadataError = await Assert.ThrowsAsync<PackageIndexException>(
            () => new PackageArtifactManifestReader().ReadAsync(buildMetadataManifestPath, CancellationToken.None));

        Assert.Equal("0.1.0", stableManifest.PackageVersion);
        Assert.Equal(PackageVersion, prereleaseManifest.PackageVersion);
        Assert.Contains("stable", stablePolicyError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("prerelease", prereleasePolicyError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("build metadata", buildMetadataError.Message, StringComparison.OrdinalIgnoreCase);

        static async Task WriteManifestAsync(string manifestPath, string packageVersion)
        {
            await File.WriteAllTextAsync(
                manifestPath,
                $$"""
                {
                  "schema_version": 1,
                  "package_version": "{{packageVersion}}",
                  "generated_at_utc": "2026-05-12T00:00:00Z",
                  "entries": [
                    {
                      "package_id": "ForgeTrust.AppSurface.Web",
                      "project_path": "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                      "decision": "publish",
                      "artifact_file_name": "ForgeTrust.AppSurface.Web.{{packageVersion}}.nupkg",
                      "sha512": "abc",
                      "is_tool": false
                    }
                  ]
                }
                """,
                Encoding.UTF8);
        }
    }

    [Fact]
    public void PackageProofWorkDirectory_TryDeleteIgnoresIoException()
    {
        var deleteCalls = 0;

        PackageProofWorkDirectory.TryDelete(
            "temporary-proof-workspace",
            static _ => true,
            _ =>
            {
                deleteCalls++;
                throw new IOException("in use");
            });

        Assert.Equal(1, deleteCalls);
    }

    [Fact]
    public void PackageProofWorkDirectory_TryDeleteIgnoresUnauthorizedAccessException()
    {
        var deleteCalls = 0;

        PackageProofWorkDirectory.TryDelete(
            "temporary-proof-workspace",
            static _ => true,
            _ =>
            {
                deleteCalls++;
                throw new UnauthorizedAccessException("access denied");
            });

        Assert.Equal(1, deleteCalls);
    }

    private PackageArtifactRequest CreatePackageWorkflowRequest()
    {
        var artifacts = TestPathUtils.PathUnder(_repositoryRoot, "artifacts");
        return new PackageArtifactRequest(
            _repositoryRoot,
            ManifestPath,
            artifacts,
            TestPathUtils.PathUnder(artifacts, "package-validation-report.md"),
            PackageVersion,
            TestPathUtils.PathUnder(artifacts, "package-artifact-manifest.json"),
            TestPathUtils.PathUnder(artifacts, "coverage-proof"),
            TestPathUtils.PathUnder(artifacts, "coverage-proof.md"),
            TestPathUtils.PathUnder(artifacts, "docs-proof"),
            TestPathUtils.PathUnder(artifacts, "docs-proof.md"),
            "https://api.nuget.org/v3/index.json");
    }

    private PackagePublishPlanResolver CreateWebPackageResolver() =>
        CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            [WebProject] = CreateMetadata(WebProject, WebPackage)
        });

    private async Task<PackageArtifactRequest> PrepareWebArtifactWorkflowAsync()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Install this first.
                includes: Base web hosting.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
            """);
        await WriteFileAsync(WebProject, "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("packages/third-party-payloads.yml",
            """
            schema_version: 1
            audits:
              - id: workflow-fixture-proof
                package_id: ForgeTrust.AppSurface.Web
                applies_to:
                  - README.md
                evidence_kind: fixture_audit
                source_paths:
                  - packages/package-index.yml
                reason: Keeps the workflow test focused on command orchestration.
                reviewed_on: 2026-06-07
                source: test fixture
                revalidate_when: fixture changes.
            """);
        return CreatePackageWorkflowRequest();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackageArtifactWorkflow_RunsRestoreBuildPackAndWritesReport(bool nestedCoverageReport)
    {
        var request = await PrepareWebArtifactWorkflowAsync();
        var artifactDirectory = request.ArtifactsOutputPath;
        var coverageDirectory = nestedCoverageReport
            ? TestPathUtils.PathUnder(artifactDirectory, "reports")
            : artifactDirectory;
        if (nestedCoverageReport)
        {
            request = request with { CoverageProofReportPath = TestPathUtils.PathUnder(coverageDirectory, "coverage-proof.md") };
        }
        var reportPath = request.ReportPath;
        var artifactManifestPath = request.ArtifactManifestPath;
        var coverageProofWorkDirectory = request.CoverageProofWorkDirectory;
        Directory.CreateDirectory(artifactDirectory);
        Directory.CreateDirectory(CombineSafeChildPath(coverageProofWorkDirectory, "consumer"));
        var staleCoverageProofProject = CombineSafeChildPath(coverageProofWorkDirectory, "consumer/Stale.csproj");
        await File.WriteAllTextAsync(staleCoverageProofProject, "<Project />", Encoding.UTF8);
        var stalePackage = CombineSafeChildPath(artifactDirectory, "stale.nupkg");
        var staleSymbolPackage = CombineSafeChildPath(artifactDirectory, "stale.snupkg");
        await File.WriteAllTextAsync(stalePackage, "old package", Encoding.UTF8);
        await File.WriteAllTextAsync(staleSymbolPackage, "old symbol package", Encoding.UTF8);
        var commandRunner = new RecordingCommandRunner();
        var coverageProofWorkflow = new RecordingCoverageCliConsumerProofWorkflow(succeeded: true);
        var docsProofWorkflow = new RecordingDocsPackageConsumerProofWorkflow(succeeded: true);
        var workflow = new PackageArtifactWorkflow(
            CreateWebPackageResolver(),
            commandRunner,
            new PackageArtifactValidator(),
            coverageProofWorkflow,
            docsProofWorkflow);

        var report = await workflow.RunAsync(request);

        Assert.Single(report.Entries);
        Assert.Single(coverageProofWorkflow.Requests);
        Assert.Single(docsProofWorkflow.Requests);
        Assert.Equal(["dotnet restore", "dotnet build", "dotnet pack"], commandRunner.OperationNames);
        var restoreCommand = Assert.Single(commandRunner.Requests, request => request.OperationName == "dotnet restore");
        Assert.Equal(
            ["restore", "ForgeTrust.AppSurface.slnx", "--configfile", "NuGet.package-gate.config"],
            restoreCommand.Arguments.Take(4));
        Assert.DoesNotContain("--source", restoreCommand.Arguments);
        Assert.Contains("/p:ContinuousIntegrationBuild=true", restoreCommand.Arguments);
        Assert.DoesNotContain("/p:TailwindRuntimeBinaryResolutionEnabled=true", restoreCommand.Arguments);
        var packCommand = Assert.Single(commandRunner.Requests, request => request.OperationName == "dotnet pack");
        Assert.Contains("--no-restore", packCommand.Arguments);
        Assert.Contains("--no-build", packCommand.Arguments);
        Assert.Contains($"/p:Version={PackageVersion}", packCommand.Arguments);
        Assert.Contains($"/p:PackageVersion={PackageVersion}", packCommand.Arguments);
        Assert.Contains("/p:ContinuousIntegrationBuild=true", packCommand.Arguments);
        Assert.DoesNotContain("/p:TailwindRuntimeBinaryResolutionEnabled=true", packCommand.Arguments);
        Assert.Equal("true", packCommand.Environment!["CI"]);
        var buildCommand = Assert.Single(commandRunner.Requests, request => request.OperationName == "dotnet build");
        Assert.Contains($"/p:Version={PackageVersion}", buildCommand.Arguments);
        Assert.Contains($"/p:PackageVersion={PackageVersion}", buildCommand.Arguments);
        Assert.Contains("/p:ContinuousIntegrationBuild=true", buildCommand.Arguments);
        Assert.DoesNotContain("/p:TailwindRuntimeBinaryResolutionEnabled=true", buildCommand.Arguments);
        Assert.False(File.Exists(stalePackage));
        Assert.False(File.Exists(staleSymbolPackage));
        Assert.False(File.Exists(staleCoverageProofProject));
        Assert.True(File.Exists(reportPath), $"Expected report at {reportPath}.");
        Assert.Contains("Coverage CLI consumer proof", await File.ReadAllTextAsync(reportPath), StringComparison.Ordinal);
        Assert.Contains("Docs package consumer proof", await File.ReadAllTextAsync(reportPath), StringComparison.Ordinal);
        Assert.True(File.Exists(request.CoverageProofReportPath));
        var coverageEvidencePath = TestPathUtils.PathUnder(coverageDirectory, "coverage-cli-consumer-proof.evidence.json");
        Assert.True(File.Exists(coverageEvidencePath), $"Expected public-safe evidence at {coverageEvidencePath}.");
        using var evidenceDocument = JsonDocument.Parse(await File.ReadAllTextAsync(coverageEvidencePath));
        Assert.Equal(
            ["schemaVersion", "verdict", "packageVersion", "packageArtifactDigest", "driverBoundary", "raw", "merged", "failures"],
            evidenceDocument.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(
            ["runner", "integration", "directPackages", "assuranceLevel"],
            evidenceDocument.RootElement.GetProperty("driverBoundary").EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(
            ["outcome", "invariants"],
            evidenceDocument.RootElement.GetProperty("raw").EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(
            ["outcome", "invariants"],
            evidenceDocument.RootElement.GetProperty("merged").EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(1, evidenceDocument.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.True(File.Exists(artifactManifestPath), $"Expected artifact manifest at {artifactManifestPath}.");
    }

    [Fact]
    public async Task PackageArtifactWorkflow_IncludesRestoreStandardOutputWhenRepositoryRestoreFails()
    {
        var request = await PrepareWebArtifactWorkflowAsync();
        var commandRunner = new FailedRepositoryRestoreCommandRunner();
        var workflow = new PackageArtifactWorkflow(
            CreateWebPackageResolver(),
            commandRunner,
            new PackageArtifactValidator(),
            new RecordingCoverageCliConsumerProofWorkflow(succeeded: true),
            new RecordingDocsPackageConsumerProofWorkflow(succeeded: true));

        var error = await Assert.ThrowsAsync<PackageIndexException>(() => workflow.RunAsync(request));

        Assert.Contains("restore stdout diagnostic", error.Message, StringComparison.Ordinal);
        var restoreRequest = Assert.Single(commandRunner.Requests);
        Assert.Equal("dotnet restore", restoreRequest.OperationName);
        Assert.True(restoreRequest.IncludeStandardOutputOnFailure);
    }

    /// <summary>Named runs of the Tailwind proof and subsequent publication steps.</summary>
    public enum TailwindProofCase
    {
        /// <summary>The Tailwind command fails and both diagnostics are writable.</summary>
        ProofFailed,

        /// <summary>The Tailwind command fails and the proof report cannot be written.</summary>
        ProofReportUnwritable,

        /// <summary>The Tailwind command fails and the validation report cannot be written.</summary>
        ValidationReportUnwritable,

        /// <summary>A local run completes without a producer identity.</summary>
        LocalSuccess,

        /// <summary>A trusted producer writes a proof subject.</summary>
        ProducerSuccess,

        /// <summary>The consumer assets omit the required Tailwind package.</summary>
        InvalidClosure,

        /// <summary>The later LikeC4 proof fails after Tailwind succeeds.</summary>
        LikeC4Failed,

        /// <summary>A validated artifact disappears before the manifest is written.</summary>
        ManifestFailed,

        /// <summary>Coverage cancels the run after a successful Tailwind proof.</summary>
        CancelledDuringCoverage,

        /// <summary>The Tailwind proof itself is cancelled.</summary>
        CancelledDuringTailwind
    }

    [Theory]
    [InlineData(TailwindProofCase.ProofFailed)]
    [InlineData(TailwindProofCase.ProofReportUnwritable)]
    [InlineData(TailwindProofCase.ValidationReportUnwritable)]
    [InlineData(TailwindProofCase.LocalSuccess)]
    [InlineData(TailwindProofCase.ProducerSuccess)]
    [InlineData(TailwindProofCase.InvalidClosure)]
    [InlineData(TailwindProofCase.LikeC4Failed)]
    [InlineData(TailwindProofCase.ManifestFailed)]
    [InlineData(TailwindProofCase.CancelledDuringCoverage)]
    [InlineData(TailwindProofCase.CancelledDuringTailwind)]
    public async Task PackageArtifactWorkflow_HandlesTailwindProofEvidenceLifecycle(TailwindProofCase scenario)
    {
        var (request, tailwindProofReportPath) = await PrepareTailwindWorkflowAsync(scenario);
        var artifactDirectory = request.ArtifactsOutputPath;
        var artifactManifestPath = request.ArtifactManifestPath;
        var commandRunner = new TailwindPackageRecordingCommandRunner(scenario);
        using var cancellation = new CancellationTokenSource();
        var sourceIdentityChecks = new List<(string RepositoryRoot, string SourceCommit)>();
        var workflow = new PackageArtifactWorkflow(
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                [WebProject] = CreateMetadata(WebProject, WebPackage),
                ["Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj"] = CreateMetadata(
                    "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
                    "ForgeTrust.AppSurface.Web.Tailwind"),
                [LikeC4Project] = CreateMetadata(LikeC4Project, LikeC4Package)
            }),
            commandRunner,
            new PackageArtifactValidator(),
            new RecordingCoverageCliConsumerProofWorkflow(succeeded: true, onRun: report =>
            {
                if (scenario == TailwindProofCase.ManifestFailed)
                {
                    var webArtifact = Assert.Single(report.Entries, entry => entry.PackageId == WebPackage);
                    File.Delete(webArtifact.ArtifactPath);
                }

                if (scenario == TailwindProofCase.CancelledDuringCoverage)
                {
                    cancellation.Cancel();
                }
            }),
            new RecordingDocsPackageConsumerProofWorkflow(succeeded: true),
            (repositoryRoot, sourceCommit, _) =>
            {
                sourceIdentityChecks.Add((repositoryRoot, sourceCommit));
                return Task.CompletedTask;
            });

        var includeProducerIdentity = scenario is TailwindProofCase.ProducerSuccess
            or TailwindProofCase.InvalidClosure
            or TailwindProofCase.LikeC4Failed
            or TailwindProofCase.ManifestFailed
            or TailwindProofCase.CancelledDuringCoverage;
        var sourceCommit = new string('a', 40);
        if (includeProducerIdentity)
        {
            request = request with
            {
                RepositoryId = "1",
                ProducerRunId = "123",
                ProducerAttempt = "1",
                SourceCommit = sourceCommit
            };
        }

        PackageIndexException? proofFailure = null;
        if (IsTailwindProofFailure(scenario))
        {
            proofFailure = await Assert.ThrowsAsync<PackageIndexException>(() => workflow.RunAsync(request, cancellation.Token));
            Assert.StartsWith("simulated tailwind proof stderr", proofFailure.Message, StringComparison.Ordinal);
        }
        else if (scenario == TailwindProofCase.InvalidClosure)
        {
            var error = await Assert.ThrowsAsync<PackageIndexException>(() => workflow.RunAsync(request, cancellation.Token));
            Assert.Contains("did not resolve the Tailwind package", error.Message, StringComparison.Ordinal);
        }
        else if (scenario == TailwindProofCase.LikeC4Failed)
        {
            var error = await Assert.ThrowsAsync<PackageIndexException>(() => workflow.RunAsync(request, cancellation.Token));
            Assert.Equal("simulated later LikeC4 proof failure", error.Message);
            Assert.Contains(commandRunner.Requests, command => command.OperationName == "LikeC4 packed consumer proof");
            Assert.False(File.Exists(artifactManifestPath));
        }
        else if (scenario == TailwindProofCase.ManifestFailed)
        {
            var error = await Assert.ThrowsAsync<PackageIndexException>(() => workflow.RunAsync(request, cancellation.Token));
            Assert.Contains("Validated artifact", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(artifactManifestPath));
        }
        else if (scenario is TailwindProofCase.CancelledDuringCoverage or TailwindProofCase.CancelledDuringTailwind)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workflow.RunAsync(request, cancellation.Token));
            Assert.False(File.Exists(artifactManifestPath));
        }
        else
        {
            await workflow.RunAsync(request, cancellation.Token);
        }

        if (includeProducerIdentity)
        {
            Assert.Equal([(_repositoryRoot, sourceCommit)], sourceIdentityChecks);
        }
        else
        {
            Assert.Empty(sourceIdentityChecks);
        }

        var proofRequest = Assert.Single(commandRunner.Requests, request => request.OperationName == "Tailwind packed consumer proof");
        var workDirectory = ReadOption(proofRequest.Arguments, "--work-directory");
        var reportDestination = ReadOption(proofRequest.Arguments, "--report-path");
        Assert.False(workDirectory.StartsWith(artifactDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(tailwindProofReportPath, reportDestination);
        if (proofFailure is not null)
        {
            await AssertRetainedTailwindFailureAsync(scenario, request, workDirectory, tailwindProofReportPath, proofFailure);
            return;
        }

        Assert.False(Directory.Exists(workDirectory), "Only a failed Tailwind proof should keep its workspace.");
        var subjectPath = TestPathUtils.PathUnder(artifactDirectory, TailwindProofSubjectService.FileName);
        if (scenario == TailwindProofCase.ProducerSuccess)
        {
            await AssertTailwindSubjectAsync(request, subjectPath);
        }
        else if (scenario == TailwindProofCase.LocalSuccess)
        {
            Assert.False(File.Exists(tailwindProofReportPath), "A successful rerun should remove stale failure evidence.");
        }
        else
        {
            Assert.False(File.Exists(subjectPath));
            if (scenario == TailwindProofCase.InvalidClosure)
            {
                Assert.True(File.Exists(artifactManifestPath), "Artifact validation completed before the invalid resolved closure was rejected.");
            }
        }
    }

    private static async Task AssertTailwindSubjectAsync(PackageArtifactRequest request, string subjectPath)
    {
        Assert.True(File.Exists(subjectPath), "A successful proof with trusted producer identity should write its subject.");
        var subjectBytes = await File.ReadAllBytesAsync(subjectPath);
        var subjectHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(subjectBytes)).ToLowerInvariant();
        var validatedSubject = await TailwindProofSubjectService.ValidateAsync(
            subjectPath,
            request.ArtifactsOutputPath,
            request.ArtifactManifestPath,
            subjectHash,
            "1",
            "123",
            request.SourceCommit!,
            "456",
            CancellationToken.None);
        Assert.Equal("1", validatedSubject.RepositoryId);
        Assert.Equal("123", validatedSubject.ProducerRunId);
        Assert.Equal(request.SourceCommit!, validatedSubject.SourceCommit);
        Assert.Equal(2, validatedSubject.FirstPartyPackages.Count);
    }

    private static bool IsTailwindProofFailure(TailwindProofCase scenario) =>
        scenario is TailwindProofCase.ProofFailed
            or TailwindProofCase.ProofReportUnwritable
            or TailwindProofCase.ValidationReportUnwritable;

    private async Task<(PackageArtifactRequest Request, string ProofReportPath)> PrepareTailwindWorkflowAsync(
        TailwindProofCase scenario)
    {
        var includeLikeC4 = scenario == TailwindProofCase.LikeC4Failed;
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 5
                use_when: Host web applications.
                includes: Base web hosting.
                does_not_include: Tailwind CSS generation.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Generate Tailwind CSS.
                includes: Host-scoped Tailwind resolution.
                does_not_include: Native runtime payloads.
                start_here_path: Web/ForgeTrust.AppSurface.Web.Tailwind/README.md
            """ + Environment.NewLine + (includeLikeC4 ? LikeC4PackageEntry(order: 15) : string.Empty));
        await WriteFileAsync(WebProject, "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web.Tailwind/README.md", "# Tailwind");
        var sourceManifestPath = TestPathUtils.PathUnder(
            _repositoryRoot,
            "Web/ForgeTrust.AppSurface.Web.Tailwind/tailwind.release.json");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceManifestPath)!);
        await File.WriteAllBytesAsync(sourceManifestPath, TailwindMainPackageEntries()["build/tailwind.release.json"]);
        await WriteFileAsync("packages/third-party-payloads.yml",
            """
            schema_version: 1
            audits:
              - id: tailwind-workflow-fixture
                package_id: ForgeTrust.AppSurface.Web.Tailwind
                applies_to:
                  - README.md
                evidence_kind: fixture_audit
                source_paths:
                  - packages/package-index.yml
                reason: Keeps the workflow test focused on command orchestration.
                reviewed_on: 2026-06-07
                source: test fixture
                revalidate_when: fixture changes.
            """ + Environment.NewLine + (includeLikeC4 ? LikeC4Audit : string.Empty));
        if (includeLikeC4)
        {
            await WriteLikeC4ProjectAsync();
        }

        var request = CreatePackageWorkflowRequest();
        var artifactDirectory = request.ArtifactsOutputPath;
        var reportPath = request.ReportPath;
        var tailwindProofReportPath = TestPathUtils.PathUnder(artifactDirectory, "tailwind-package-consumer-proof.md");
        Directory.CreateDirectory(artifactDirectory);
        if (scenario == TailwindProofCase.ProofReportUnwritable)
        {
            Directory.CreateDirectory(tailwindProofReportPath);
        }
        else
        {
            await File.WriteAllTextAsync(tailwindProofReportPath, "stale successful proof", Encoding.UTF8);
        }

        if (scenario == TailwindProofCase.ValidationReportUnwritable)
        {
            Directory.CreateDirectory(reportPath);
        }

        return (request, tailwindProofReportPath);
    }

    private static async Task AssertRetainedTailwindFailureAsync(
        TailwindProofCase scenario,
        PackageArtifactRequest request,
        string workDirectory,
        string tailwindProofReportPath,
        PackageIndexException proofFailure)
    {
        var reportPath = request.ReportPath;
        Assert.True(Directory.Exists(workDirectory), "A failed proof workspace should be retained for investigation.");
        try
        {
            Assert.False(File.Exists(request.ArtifactManifestPath), "A failed Tailwind proof must not produce a publishable artifact manifest.");
            if (scenario != TailwindProofCase.ProofFailed)
            {
                var original = Assert.IsType<PackageIndexException>(proofFailure.InnerException);
                Assert.Equal("simulated tailwind proof stderr", original.Message);
                var failedReport = scenario == TailwindProofCase.ProofReportUnwritable ? tailwindProofReportPath : reportPath;
                Assert.Contains(failedReport, proofFailure.Message, StringComparison.Ordinal);
                Assert.Contains(workDirectory, proofFailure.Message, StringComparison.Ordinal);
                Assert.False(File.Exists(reportPath));
            }

            if (scenario != TailwindProofCase.ProofReportUnwritable)
            {
                var proofReport = await File.ReadAllTextAsync(tailwindProofReportPath);
                Assert.Contains("Status: **failed**", proofReport, StringComparison.Ordinal);
                Assert.Contains("simulated tailwind proof stderr", proofReport, StringComparison.Ordinal);
            }

            if (scenario == TailwindProofCase.ProofFailed)
            {
                var validationReport = await File.ReadAllTextAsync(reportPath);
                Assert.Contains("Workspace retained for investigation", validationReport, StringComparison.Ordinal);
                Assert.Contains(workDirectory, validationReport, StringComparison.Ordinal);
                Assert.Contains("simulated tailwind proof stderr", validationReport, StringComparison.Ordinal);
            }
        }
        finally
        {
            PackageProofWorkDirectory.TryDelete(workDirectory);
        }
    }

    [Fact]
    public async Task PackageArtifactWorkflow_DoesNotWriteArtifactManifestWhenCoverageProofFails()
    {
        var request = await PrepareWebArtifactWorkflowAsync();
        var artifactDirectory = request.ArtifactsOutputPath;
        var reportPath = request.ReportPath;
        var artifactManifestPath = request.ArtifactManifestPath;
        Directory.CreateDirectory(artifactDirectory);
        await File.WriteAllTextAsync(artifactManifestPath, "stale manifest", Encoding.UTF8);
        var workflow = new PackageArtifactWorkflow(
            CreateWebPackageResolver(),
            new RecordingCommandRunner(),
            new PackageArtifactValidator(),
            new RecordingCoverageCliConsumerProofWorkflow(succeeded: false),
            new RecordingDocsPackageConsumerProofWorkflow(succeeded: true));

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(request));

        Assert.Contains("Coverage CLI consumer proof failed", error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(reportPath), $"Expected failure report at {reportPath}.");
        Assert.Contains("First failure", await File.ReadAllTextAsync(reportPath), StringComparison.Ordinal);
        Assert.False(File.Exists(artifactManifestPath), "A failed proof must not leave a publish-ready manifest.");
    }

    [Fact]
    public async Task CoverageProofEvidenceWriter_RejectsSymbolicLinkDestination()
    {
        var evidenceDirectory = CombineSafeChildPath(_repositoryRoot, "evidence");
        Directory.CreateDirectory(evidenceDirectory);
        var evidencePath = CombineSafeChildPath(evidenceDirectory, "coverage-cli-consumer-proof.evidence.json");
        var redirectedPath = CombineSafeChildPath(_repositoryRoot, "redirected-evidence.json");
        try
        {
            File.CreateSymbolicLink(evidencePath, redirectedPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        var writeException = await Assert.ThrowsAsync<PackageIndexException>(
            () => PackageArtifactWorkflow.WriteCoverageProofEvidenceAsync(evidencePath, "{}", evidenceDirectory, CancellationToken.None));

        Assert.Contains("symbolic link", writeException.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(redirectedPath));
    }

    [Fact]
    public async Task CoverageProofEvidenceWriter_RejectsSymbolicLinkBelowTrustedRoot()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        var redirectedDirectory = CombineSafeChildPath(_repositoryRoot, "redirected");
        var linkedDirectory = CombineSafeChildPath(artifactDirectory, "linked");
        Directory.CreateDirectory(artifactDirectory);
        Directory.CreateDirectory(redirectedDirectory);
        try
        {
            Directory.CreateSymbolicLink(linkedDirectory, redirectedDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        var evidencePath = CombineSafeChildPath(linkedDirectory, "coverage-cli-consumer-proof.evidence.json");
        var writeException = await Assert.ThrowsAsync<PackageIndexException>(
            () => PackageArtifactWorkflow.WriteCoverageProofEvidenceAsync(evidencePath, "{}", artifactDirectory, CancellationToken.None));

        Assert.Contains("regular existing directory", writeException.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(CombineSafeChildPath(redirectedDirectory, "coverage-cli-consumer-proof.evidence.json")));
    }

    [Fact]
    public async Task CoverageProofEvidenceWriter_RejectsMissingTrustedRoot()
    {
        var missingRoot = CombineSafeChildPath(_repositoryRoot, "missing-artifacts");
        var evidencePath = CombineSafeChildPath(missingRoot, "coverage-cli-consumer-proof.evidence.json");

        var writeException = await Assert.ThrowsAsync<PackageIndexException>(
            () => PackageArtifactWorkflow.WriteCoverageProofEvidenceAsync(evidencePath, "{}", missingRoot, CancellationToken.None));

        Assert.Contains("regular existing directory", writeException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageProofEvidenceWriter_RejectsBareEvidenceFileName()
    {
        var writeException = await Assert.ThrowsAsync<PackageIndexException>(
            () => PackageArtifactWorkflow.WriteCoverageProofEvidenceAsync(
                "coverage-cli-consumer-proof.evidence.json",
                "{}",
                _repositoryRoot,
                CancellationToken.None));

        Assert.Contains("does not have a parent directory", writeException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageProofEvidenceWriter_RejectsEvidenceOutsideTrustedRoot()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        var outsideDirectory = CombineSafeChildPath(_repositoryRoot, "outside");
        Directory.CreateDirectory(artifactDirectory);
        Directory.CreateDirectory(outsideDirectory);
        var evidencePath = CombineSafeChildPath(outsideDirectory, "coverage-cli-consumer-proof.evidence.json");

        var writeException = await Assert.ThrowsAsync<PackageIndexException>(
            () => PackageArtifactWorkflow.WriteCoverageProofEvidenceAsync(evidencePath, "{}", artifactDirectory, CancellationToken.None));

        Assert.Contains("must be contained", writeException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageProofEvidenceWriter_RejectsExistingDirectoryDestination()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var evidencePath = CombineSafeChildPath(artifactDirectory, "coverage-cli-consumer-proof.evidence.json");
        Directory.CreateDirectory(evidencePath);

        var writeException = await Assert.ThrowsAsync<PackageIndexException>(
            () => PackageArtifactWorkflow.WriteCoverageProofEvidenceAsync(evidencePath, "{}", artifactDirectory, CancellationToken.None));

        Assert.Contains("must be a regular file or absent", writeException.Message, StringComparison.Ordinal);
        Assert.Contains("directory already exists", writeException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageProofEvidenceWriter_RejectsMissingDirectoryBelowTrustedRoot()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var evidencePath = CombineSafeChildPath(
            CombineSafeChildPath(artifactDirectory, "missing"),
            "coverage-cli-consumer-proof.evidence.json");

        var writeException = await Assert.ThrowsAsync<PackageIndexException>(
            () => PackageArtifactWorkflow.WriteCoverageProofEvidenceAsync(evidencePath, "{}", artifactDirectory, CancellationToken.None));

        Assert.Contains("regular existing directory", writeException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageProofEvidenceWriter_CleansTemporaryFileWhenCanceled()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var evidencePath = CombineSafeChildPath(artifactDirectory, "coverage-cli-consumer-proof.evidence.json");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => PackageArtifactWorkflow.WriteCoverageProofEvidenceAsync(evidencePath, "{}", artifactDirectory, cancellation.Token));

        Assert.Empty(Directory.EnumerateFiles(artifactDirectory, ".coverage-cli-consumer-proof.evidence.json.*.tmp", SearchOption.TopDirectoryOnly));
        Assert.False(File.Exists(evidencePath));
    }

    [Fact]
    public async Task CoverageProofEvidenceWriter_CleansTemporaryFileWhenCanceledAfterCreation()
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var evidencePath = CombineSafeChildPath(artifactDirectory, "coverage-cli-consumer-proof.evidence.json");
        using var cancellation = new CancellationTokenSource();
        string? temporaryPath = null;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => PackageArtifactWorkflow.WriteCoverageProofEvidenceAsync(
                evidencePath,
                "{}",
                artifactDirectory,
                cancellation.Token,
                path =>
                {
                    temporaryPath = path;
                    Assert.True(File.Exists(path));
                    cancellation.Cancel();
                }));

        Assert.NotNull(temporaryPath);
        Assert.False(File.Exists(temporaryPath));
        Assert.False(File.Exists(evidencePath));
    }

    [Fact]
    public async Task PackageArtifactWorkflow_DoesNotWriteArtifactManifestWhenBothProofsFail()
    {
        var request = await PrepareWebArtifactWorkflowAsync();
        var artifactDirectory = request.ArtifactsOutputPath;
        var reportPath = request.ReportPath;
        var artifactManifestPath = request.ArtifactManifestPath;
        var docsProofReportPath = request.DocsProofReportPath;
        Directory.CreateDirectory(artifactDirectory);
        await File.WriteAllTextAsync(artifactManifestPath, "stale manifest", Encoding.UTF8);
        var workflow = new PackageArtifactWorkflow(
            CreateWebPackageResolver(),
            new RecordingCommandRunner(),
            new PackageArtifactValidator(),
            new RecordingCoverageCliConsumerProofWorkflow(succeeded: false),
            new RecordingDocsPackageConsumerProofWorkflow(succeeded: false));

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(request));

        Assert.Contains("Coverage CLI consumer proof failed", error.Message, StringComparison.Ordinal);
        Assert.Contains("Docs package consumer proof failed", error.Message, StringComparison.Ordinal);
        Assert.Contains(CombineSafeChildPath(artifactDirectory, "coverage-proof.md"), error.Message, StringComparison.Ordinal);
        Assert.Contains(docsProofReportPath, error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(reportPath), $"Expected failure report at {reportPath}.");
        Assert.True(File.Exists(docsProofReportPath), $"Expected Docs proof report at {docsProofReportPath}.");
        Assert.Contains("Docs package consumer proof", await File.ReadAllTextAsync(reportPath), StringComparison.Ordinal);
        Assert.Contains("First failure", await File.ReadAllTextAsync(docsProofReportPath), StringComparison.Ordinal);
        Assert.False(File.Exists(artifactManifestPath), "A failed Docs proof must not leave a publish-ready manifest.");
    }

    [Fact]
    public async Task TailwindRuntimeBinaryResolutionWorkflowPolicy_KeepsSolutionBuildsAndPackageValidationEnabled()
    {
        var repositoryRoot = GetRepositoryRoot();
        var buildWorkflow = await File.ReadAllTextAsync(CombineSafeChildPath(repositoryRoot, ".github/workflows/build.yml"));
        var codeQualityWorkflow = await File.ReadAllTextAsync(CombineSafeChildPath(repositoryRoot, ".github/workflows/code-quality.yml"));
        var vcsIgnoreParityWorkflow = await File.ReadAllTextAsync(CombineSafeChildPath(repositoryRoot, ".github/workflows/vcs-ignore-parity.yml"));
        var packageGateWorkflow = await File.ReadAllTextAsync(CombineSafeChildPath(repositoryRoot, ".github/workflows/package-gate.yml"));
        var packageChecksProducer = await File.ReadAllTextAsync(CombineSafeChildPath(repositoryRoot,
            "tools/ForgeTrust.AppSurface.Evidence.Validation/PackageChecksProducer.cs"));
        var packageArtifactsWorkflow = await File.ReadAllTextAsync(CombineSafeChildPath(repositoryRoot, ".github/workflows/package-artifacts.yml"));
        var prereleasePublishWorkflow = await File.ReadAllTextAsync(CombineSafeChildPath(repositoryRoot, ".github/workflows/nuget-prerelease-publish.yml"));
        var stablePublishWorkflow = await File.ReadAllTextAsync(CombineSafeChildPath(repositoryRoot, ".github/workflows/nuget-stable-publish.yml"));
        const string disabledRuntimeResolutionSetting =
            """(?im)(?:^\s*TailwindRuntimeBinaryResolutionEnabled:\s*(?:"false"|'false'|false)\s*$|(?:^|\s)(?:env\s+)?TailwindRuntimeBinaryResolutionEnabled=false\b|(?:/p:|-p:|/property:|-property:)(?:[^\s'"]*;)*TailwindRuntimeBinaryResolutionEnabled=false\b)""";

        const string coverageSecurityJobStartMarker = "  coverage-security-platform:";
        const string coverageSecurityJobEndMarker = "\n  keycloak-theme-evidence:";
        var coverageSecurityJobStart = buildWorkflow.IndexOf(coverageSecurityJobStartMarker, StringComparison.Ordinal);
        Assert.True(coverageSecurityJobStart >= 0, "The coverage security workflow job must remain defined.");
        var coverageSecurityJobEnd = buildWorkflow.IndexOf(coverageSecurityJobEndMarker, coverageSecurityJobStart, StringComparison.Ordinal);
        Assert.True(coverageSecurityJobEnd > coverageSecurityJobStart, "The coverage security workflow job must end before the Keycloak evidence job.");
        var coverageSecurityJob = buildWorkflow[coverageSecurityJobStart..coverageSecurityJobEnd];
        var buildWorkflowWithoutCoverageSecurityJob = buildWorkflow.Remove(
            coverageSecurityJobStart,
            coverageSecurityJobEnd - coverageSecurityJobStart);

        Assert.DoesNotMatch(disabledRuntimeResolutionSetting, buildWorkflowWithoutCoverageSecurityJob);
        Assert.Contains("/p:TailwindEnabled=false", coverageSecurityJob, StringComparison.Ordinal);
        Assert.Contains("Prepare generated docs stylesheet for coverage security tests", coverageSecurityJob, StringComparison.Ordinal);
        Assert.Contains("Web/ForgeTrust.AppSurface.Docs/wwwroot/css/site.gen.css", coverageSecurityJob, StringComparison.Ordinal);
        Assert.DoesNotContain("/p:TailwindEnabled=false", buildWorkflowWithoutCoverageSecurityJob, StringComparison.Ordinal);
        Assert.DoesNotMatch(disabledRuntimeResolutionSetting, codeQualityWorkflow);
        Assert.Contains("ForgeTrust.AppSurface.Web.Tailwind.Runtime.linux-x64.csproj", vcsIgnoreParityWorkflow, StringComparison.Ordinal);
        Assert.Contains("Run and verify scoped package evidence", packageGateWorkflow, StringComparison.Ordinal);
        Assert.Contains("run --scope packages", packageGateWorkflow, StringComparison.Ordinal);
        Assert.Contains("verify --scope packages", packageGateWorkflow, StringComparison.Ordinal);
        Assert.Contains("--policy .github/evidence.policy.json", packageGateWorkflow, StringComparison.Ordinal);
        Assert.Contains("--manifest \"$proof/evidence-manifest.json\" --artifact-root \"$proof/artifacts\"", packageGateWorkflow, StringComparison.Ordinal);
        Assert.DoesNotContain("package-evidence-*/package-checks/**", packageGateWorkflow, StringComparison.Ordinal);
        Assert.DoesNotContain("package-evidence-*/package-checks/artifacts/**", packageGateWorkflow, StringComparison.Ordinal);
        Assert.Contains("package-evidence-*/artifacts/**", packageGateWorkflow, StringComparison.Ordinal);
        Assert.Contains("\"--\", \"gate\"]", packageChecksProducer, StringComparison.Ordinal);
        Assert.Contains("\"--\", \"verify\"]", packageChecksProducer, StringComparison.Ordinal);
        Assert.Contains("\"--\", \"verify-packages\",", packageChecksProducer, StringComparison.Ordinal);
        Assert.Contains("\"--package-version\", version", packageChecksProducer, StringComparison.Ordinal);
        Assert.DoesNotMatch(disabledRuntimeResolutionSetting, packageChecksProducer);
        Assert.DoesNotContain("TailwindRuntimeBinaryResolutionEnabled: \"true\"", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("Upload package validation diagnostics", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("if: ${{ always() }}", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof.md", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof.evidence.json", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof/NuGet.tool.config", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof/consumer/NuGet.config", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof/consumer/TestResults/**", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof/logs/**", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("docs-package-consumer-proof.md", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("docs-package-consumer-proof/consumer/NuGet.config", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("docs-package-consumer-proof/consumer/packages.lock.json", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("docs-package-consumer-proof/consumer/obj/project.assets.json", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.DoesNotContain("coverage-cli-consumer-proof/**", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("Upload package validation diagnostics", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("Upload package validation diagnostics", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("appsurface-prerelease-validation-diagnostics", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("appsurface-stable-validation-diagnostics", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof/NuGet.tool.config", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof.evidence.json", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof/NuGet.tool.config", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof.evidence.json", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof/consumer/NuGet.config", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof/consumer/NuGet.config", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof/consumer/TestResults/**", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof/consumer/TestResults/**", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof/logs/**", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("coverage-cli-consumer-proof/logs/**", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("docs-package-consumer-proof.md", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("docs-package-consumer-proof.md", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("docs-package-consumer-proof/consumer/NuGet.config", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("docs-package-consumer-proof/consumer/NuGet.config", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("docs-package-consumer-proof/consumer/packages.lock.json", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("docs-package-consumer-proof/consumer/packages.lock.json", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("docs-package-consumer-proof/consumer/obj/project.assets.json", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("docs-package-consumer-proof/consumer/obj/project.assets.json", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.DoesNotContain("coverage-cli-consumer-proof/**", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.DoesNotContain("coverage-cli-consumer-proof/**", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.DoesNotContain("docs-package-consumer-proof/**", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.DoesNotContain("docs-package-consumer-proof/**", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.DoesNotContain("docs-package-consumer-proof/**", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("Upload package artifacts", packageArtifactsWorkflow, StringComparison.Ordinal);
        Assert.Contains("Upload frozen producer bundle", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("Upload frozen producer bundle", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("artifact-ids: ${{ env.PRODUCER_ARTIFACT_ID }}", prereleasePublishWorkflow, StringComparison.Ordinal);
        Assert.Contains("artifact-ids: ${{ env.PRODUCER_ARTIFACT_ID }}", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.DoesNotMatch(disabledRuntimeResolutionSetting, packageGateWorkflow);
        Assert.DoesNotMatch(disabledRuntimeResolutionSetting, packageArtifactsWorkflow);
        Assert.DoesNotMatch(disabledRuntimeResolutionSetting, stablePublishWorkflow);
        Assert.DoesNotContain("cache: true", stablePublishWorkflow, StringComparison.Ordinal);
        Assert.Matches(disabledRuntimeResolutionSetting, "-p:TailwindRuntimeBinaryResolutionEnabled=false");
        Assert.Matches(disabledRuntimeResolutionSetting, "/property:TailwindRuntimeBinaryResolutionEnabled=false");
        Assert.Matches(disabledRuntimeResolutionSetting, "-property:TailwindRuntimeBinaryResolutionEnabled=false");
        Assert.Matches(disabledRuntimeResolutionSetting, "/p:Configuration=Debug;TailwindRuntimeBinaryResolutionEnabled=false");
        Assert.Matches(disabledRuntimeResolutionSetting, "-property:Configuration=Debug;TailwindRuntimeBinaryResolutionEnabled=false");
        Assert.Matches(disabledRuntimeResolutionSetting, "TailwindRuntimeBinaryResolutionEnabled=false dotnet build");
        Assert.Matches(disabledRuntimeResolutionSetting, "env TailwindRuntimeBinaryResolutionEnabled=false dotnet build");
    }

    [Fact]
    public async Task TailwindNativeHostEvidenceWorkflowPolicy_FailsClosedBeforeNuGetPublication()
    {
        var repositoryRoot = GetRepositoryRoot();
        var nativeHostWorkflow = await File.ReadAllTextAsync(
            CombineSafeChildPath(repositoryRoot, ".github/workflows/tailwind-native-host-evidence.yml"));
        var prereleaseWorkflow = await File.ReadAllTextAsync(
            CombineSafeChildPath(repositoryRoot, ".github/workflows/nuget-prerelease-publish.yml"));
        var stableWorkflow = await File.ReadAllTextAsync(
            CombineSafeChildPath(repositoryRoot, ".github/workflows/nuget-stable-publish.yml"));

        Assert.Contains("workflow_call:", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.DoesNotContain("workflow_dispatch:", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("TAILWIND_NATIVE_HOST_RUNNERS", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("aggregate-evidence:", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("needs.host-matrix-preflight.outputs.valid == 'true'", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("shell: bash", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("--producer-artifact-id \"$PRODUCER_ARTIFACT_ID\"", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("--expected-subject-sha256 \"$EXPECTED_SUBJECT_SHA256\"", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("verify-tailwind-consumer", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("--mode release", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("--expected-rid \"$RID\"", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("resolve-native-evidence", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("--host-artifacts-map \"$HOST_MAP\"", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("linux-x64", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("linux-arm64", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("osx-x64", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("osx-arm64", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("win-x64", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.DoesNotContain("runner-label", nativeHostWorkflow, StringComparison.Ordinal);
        Assert.Contains("native-host-evidence", prereleaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("native-host-evidence", stableWorkflow, StringComparison.Ordinal);
        Assert.Contains("source_commit: ${{ needs.validate-tag.outputs.tag-commit }}", prereleaseWorkflow, StringComparison.Ordinal);
        Assert.Contains("source_commit: ${{ needs.validate-tag.outputs.tag-commit }}", stableWorkflow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackageArtifactWorkflow_RequiresCompleteCanonicalProducerIdentityBeforePackaging()
    {
        await WriteFileAsync("packages/package-index.yml", "packages: []\n");
        var commandRunner = new RecordingCommandRunner();
        var workflow = new PackageArtifactWorkflow(
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)),
            commandRunner,
            new PackageArtifactValidator(),
            new RecordingCoverageCliConsumerProofWorkflow(succeeded: true),
            new RecordingDocsPackageConsumerProofWorkflow(succeeded: true));
        var request = new PackageArtifactRequest(
            _repositoryRoot,
            ManifestPath,
            CombineSafeChildPath(_repositoryRoot, "artifacts"),
            CombineSafeChildPath(_repositoryRoot, "report.md"),
            PackageVersion,
            CombineSafeChildPath(_repositoryRoot, "artifact-manifest.json"),
            CombineSafeChildPath(_repositoryRoot, "coverage-proof"),
            CombineSafeChildPath(_repositoryRoot, "coverage-proof.md"),
            CombineSafeChildPath(_repositoryRoot, "docs-proof"),
            CombineSafeChildPath(_repositoryRoot, "docs-proof.md"),
            "https://example.test/nuget",
            RepositoryId: "1");

        var incomplete = await Assert.ThrowsAsync<PackageIndexException>(() => workflow.RunAsync(request));
        var nonCanonical = await Assert.ThrowsAsync<PackageIndexException>(() => workflow.RunAsync(request with
        {
            RepositoryId = "01",
            ProducerRunId = "123",
            ProducerAttempt = "1",
            SourceCommit = new string('a', 40)
        }));
        var untrustedCheckout = await Assert.ThrowsAsync<PackageIndexException>(() => workflow.RunAsync(request with
        {
            ProducerRunId = "123",
            ProducerAttempt = "1",
            SourceCommit = new string('a', 40)
        }));

        Assert.Contains("must be supplied together", incomplete.Message, StringComparison.Ordinal);
        Assert.Contains("canonical decimal", nonCanonical.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Exact-source git check failed", untrustedCheckout.Message, StringComparison.Ordinal);
        Assert.Empty(commandRunner.Requests);
    }

    [Fact]
    public async Task PackageArtifactWorkflow_ThrowsWhenRequestPathsAreInvalid()
    {
        var workflow = new PackageArtifactWorkflow(
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)),
            new RecordingCommandRunner(),
            new PackageArtifactValidator(),
            new RecordingCoverageCliConsumerProofWorkflow(succeeded: true),
            new RecordingDocsPackageConsumerProofWorkflow(succeeded: true));
        var missingRepository = CombineSafeChildPath(_repositoryRoot, "missing");
        var missingRepositoryError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(new PackageArtifactRequest(
                missingRepository,
                CombineSafeChildPath(missingRepository, "packages/package-index.yml"),
                CombineSafeChildPath(missingRepository, "artifacts"),
                CombineSafeChildPath(missingRepository, "report.md"),
                PackageVersion,
                CombineSafeChildPath(missingRepository, "manifest.json"),
                CombineSafeChildPath(missingRepository, "proof"),
                CombineSafeChildPath(missingRepository, "proof.md"),
                CombineSafeChildPath(missingRepository, "docs-proof"),
                CombineSafeChildPath(missingRepository, "docs-proof.md"),
                "https://api.nuget.org/v3/index.json")));

        var missingManifestError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(new PackageArtifactRequest(
                _repositoryRoot,
                ManifestPath,
                CombineSafeChildPath(_repositoryRoot, "artifacts"),
                CombineSafeChildPath(_repositoryRoot, "report.md"),
                PackageVersion,
                CombineSafeChildPath(_repositoryRoot, "manifest.json"),
                CombineSafeChildPath(_repositoryRoot, "proof"),
                CombineSafeChildPath(_repositoryRoot, "proof.md"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof.md"),
                "https://api.nuget.org/v3/index.json")));

        await WriteFileAsync("packages/package-index.yml", "packages: []");
        var missingArtifactPathError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(new PackageArtifactRequest(
                _repositoryRoot,
                ManifestPath,
                " ",
                CombineSafeChildPath(_repositoryRoot, "report.md"),
                PackageVersion,
                CombineSafeChildPath(_repositoryRoot, "manifest.json"),
                CombineSafeChildPath(_repositoryRoot, "proof"),
                CombineSafeChildPath(_repositoryRoot, "proof.md"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof.md"),
                "https://api.nuget.org/v3/index.json")));
        var missingReportPathError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(new PackageArtifactRequest(
                _repositoryRoot,
                ManifestPath,
                CombineSafeChildPath(_repositoryRoot, "artifacts"),
                "",
                PackageVersion,
                CombineSafeChildPath(_repositoryRoot, "manifest.json"),
                CombineSafeChildPath(_repositoryRoot, "proof"),
                CombineSafeChildPath(_repositoryRoot, "proof.md"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof.md"),
                "https://api.nuget.org/v3/index.json")));
        var missingArtifactManifestPathError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(new PackageArtifactRequest(
                _repositoryRoot,
                ManifestPath,
                CombineSafeChildPath(_repositoryRoot, "artifacts"),
                CombineSafeChildPath(_repositoryRoot, "report.md"),
                PackageVersion,
                "",
                CombineSafeChildPath(_repositoryRoot, "proof"),
                CombineSafeChildPath(_repositoryRoot, "proof.md"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof.md"),
                "https://api.nuget.org/v3/index.json")));
        var missingCoverageProofWorkDirectoryError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(new PackageArtifactRequest(
                _repositoryRoot,
                ManifestPath,
                CombineSafeChildPath(_repositoryRoot, "artifacts"),
                CombineSafeChildPath(_repositoryRoot, "report.md"),
                PackageVersion,
                CombineSafeChildPath(_repositoryRoot, "manifest.json"),
                "",
                CombineSafeChildPath(_repositoryRoot, "proof.md"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof.md"),
                "https://api.nuget.org/v3/index.json")));
        var missingCoverageProofReportPathError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(new PackageArtifactRequest(
                _repositoryRoot,
                ManifestPath,
                CombineSafeChildPath(_repositoryRoot, "artifacts"),
                CombineSafeChildPath(_repositoryRoot, "report.md"),
                PackageVersion,
                CombineSafeChildPath(_repositoryRoot, "manifest.json"),
                CombineSafeChildPath(_repositoryRoot, "proof"),
                "",
                CombineSafeChildPath(_repositoryRoot, "docs-proof"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof.md"),
                "https://api.nuget.org/v3/index.json")));
        var missingDocsProofWorkDirectoryError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(new PackageArtifactRequest(
                _repositoryRoot,
                ManifestPath,
                CombineSafeChildPath(_repositoryRoot, "artifacts"),
                CombineSafeChildPath(_repositoryRoot, "report.md"),
                PackageVersion,
                CombineSafeChildPath(_repositoryRoot, "manifest.json"),
                CombineSafeChildPath(_repositoryRoot, "proof"),
                CombineSafeChildPath(_repositoryRoot, "proof.md"),
                "",
                CombineSafeChildPath(_repositoryRoot, "docs-proof.md"),
                "https://api.nuget.org/v3/index.json")));
        var missingDocsProofReportPathError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(new PackageArtifactRequest(
                _repositoryRoot,
                ManifestPath,
                CombineSafeChildPath(_repositoryRoot, "artifacts"),
                CombineSafeChildPath(_repositoryRoot, "report.md"),
                PackageVersion,
                CombineSafeChildPath(_repositoryRoot, "manifest.json"),
                CombineSafeChildPath(_repositoryRoot, "proof"),
                CombineSafeChildPath(_repositoryRoot, "proof.md"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof"),
                "",
                "https://api.nuget.org/v3/index.json")));
        var overlappingProofDirectoriesError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(new PackageArtifactRequest(
                _repositoryRoot,
                ManifestPath,
                CombineSafeChildPath(_repositoryRoot, "artifacts"),
                CombineSafeChildPath(_repositoryRoot, "report.md"),
                PackageVersion,
                CombineSafeChildPath(_repositoryRoot, "manifest.json"),
                CombineSafeChildPath(_repositoryRoot, "proof"),
                CombineSafeChildPath(_repositoryRoot, "coverage-proof.md"),
                CombineSafeChildPath(_repositoryRoot, "proof/docs"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof.md"),
                "https://api.nuget.org/v3/index.json")));
        var missingSourceError = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(new PackageArtifactRequest(
                _repositoryRoot,
                ManifestPath,
                CombineSafeChildPath(_repositoryRoot, "artifacts"),
                CombineSafeChildPath(_repositoryRoot, "report.md"),
                PackageVersion,
                CombineSafeChildPath(_repositoryRoot, "manifest.json"),
                CombineSafeChildPath(_repositoryRoot, "proof"),
                CombineSafeChildPath(_repositoryRoot, "proof.md"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof"),
                CombineSafeChildPath(_repositoryRoot, "docs-proof.md"),
                "")));

        Assert.Contains("Repository root", missingRepositoryError.Message, StringComparison.Ordinal);
        Assert.Contains("Manifest", missingManifestError.Message, StringComparison.Ordinal);
        Assert.Contains("output path", missingArtifactPathError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("report path", missingReportPathError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("manifest path", missingArtifactManifestPathError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("work directory", missingCoverageProofWorkDirectoryError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("proof report path", missingCoverageProofReportPathError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Docs package consumer proof work directory", missingDocsProofWorkDirectoryError.Message, StringComparison.Ordinal);
        Assert.Contains("Docs package consumer proof report path", missingDocsProofReportPathError.Message, StringComparison.Ordinal);
        Assert.Contains("must not overlap", overlappingProofDirectoriesError.Message, StringComparison.Ordinal);
        Assert.Contains("source", missingSourceError.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProcessCommandRunner_UsesOperationSpecificFailureMessages()
    {
        var result = await Assert.ThrowsAsync<PackageIndexException>(
            () => new ProcessCommandRunner().RunAsync(
                new CommandRunRequest(
                    "dotnet",
                    ["definitely-not-a-real-dotnet-command"],
                    _repositoryRoot,
                    "dotnet pack",
                    "src/App/App.csproj",
                    "pack",
                    "packing",
                    30_000),
                CancellationToken.None));

        Assert.Contains("Failed to pack 'src/App/App.csproj' with dotnet pack", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessCommandRunner_OnlyIncludesFailedStdoutWhenRequested(bool includeStandardOutput)
    {
        var command = CreateShellCommand(OperatingSystem.IsWindows()
            ? "echo error CS798: build diagnostic & exit /b 7"
            : "printf '%s\\n' 'error CS798: build diagnostic'; exit 7");

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => new ProcessCommandRunner().RunAsync(
                new CommandRunRequest(
                    command.FileName,
                    command.Arguments,
                    _repositoryRoot,
                    "dotnet build",
                    "repository",
                    "build",
                    "building",
                    30_000,
                    IncludeStandardOutputOnFailure: includeStandardOutput),
                CancellationToken.None));

        Assert.Contains("Failed to build 'repository' with dotnet build", error.Message, StringComparison.Ordinal);
        Assert.Equal(includeStandardOutput, error.Message.Contains("error CS798: build diagnostic", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessCommandRunner_PassesEnvironmentOverrides()
    {
        var command = CreateShellCommand(OperatingSystem.IsWindows()
            ? "echo %PACKAGE_INDEX_TEST_VALUE%"
            : "printf %s \"$PACKAGE_INDEX_TEST_VALUE\"");

        var result = await new ProcessCommandRunner().RunAsync(
            new CommandRunRequest(
                command.FileName,
                command.Arguments,
                _repositoryRoot,
                "environment probe",
                "env",
                "probe",
                "probing",
                30_000,
                new Dictionary<string, string?>
                {
                    ["PACKAGE_INDEX_TEST_VALUE"] = "from-env"
                }),
            CancellationToken.None);

        Assert.Contains("from-env", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessCommandRunner_IncludesStderrWhenProcessTimesOut()
    {
        var command = CreateShellCommand(OperatingSystem.IsWindows()
            ? "echo still working 1>&2 & ping -n 6 127.0.0.1 > nul"
            : "printf 'still working' >&2; sleep 5");

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => new ProcessCommandRunner().RunAsync(
                new CommandRunRequest(
                    command.FileName,
                    command.Arguments,
                    _repositoryRoot,
                    "timeout probe",
                    "slow",
                    "probe",
                    "probing",
                    100),
                CancellationToken.None));

        Assert.Contains("timed out", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("still working", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessCommandRunner_TerminatesProcessWhenCallerCancels()
    {
        var command = CreateShellCommand(OperatingSystem.IsWindows()
            ? "ping -n 6 127.0.0.1 > nul"
            : "sleep 5");
        using var cts = new CancellationTokenSource(100);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new ProcessCommandRunner().RunAsync(
                new CommandRunRequest(
                    command.FileName,
                    command.Arguments,
                    _repositoryRoot,
                    "cancel probe",
                    "slow",
                    "probe",
                    "probing",
                    30_000),
                cts.Token));
    }

    [Fact]
    public async Task CliWrapCommandRunner_ReturnsResultWhenProcessCannotStart()
    {
        var result = await new CliWrapCommandRunner().RunAsync(
            new ExternalCommandRequest(
                "definitely-not-a-real-package-index-command",
                [],
                _repositoryRoot,
                "missing command",
                "starting missing command",
                30_000),
            CancellationToken.None);

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("missing command failed", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("definitely-not-a-real-package-index-command", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackagePublishWorkflow_PushesArtifactsInManifestOrderAndWritesLedger()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj
                product_family: appsurface
                classification: support
                publish_decision: support_publish
                order: 10
                note: Core dependency.
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 20
                use_when: Install this first.
                includes: Web.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
                expected_dependency_package_ids:
                  - ForgeTrust.AppSurface.Core
            """);
        await WriteFileAsync("ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var corePackagePath = CombineSafeChildPath(artifactDirectory, $"ForgeTrust.AppSurface.Core.{PackageVersion}.nupkg");
        var webPackagePath = CombineSafeChildPath(artifactDirectory, $"ForgeTrust.AppSurface.Web.{PackageVersion}.nupkg");
        await File.WriteAllTextAsync(corePackagePath, "core", Encoding.UTF8);
        await File.WriteAllTextAsync(webPackagePath, "web", Encoding.UTF8);
        var manifestPath = CombineSafeChildPath(artifactDirectory, "package-artifact-manifest.json");
        await new PackageArtifactManifestWriter().WriteAsync(
            new PackageArtifactValidationReport(
                PackageVersion,
                [
                    new PackageArtifactValidationReportEntry(
                        "ForgeTrust.AppSurface.Core",
                        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                        PackagePublishDecision.SupportPublish,
                        [],
                        corePackagePath),
                    new PackageArtifactValidationReportEntry(
                        "ForgeTrust.AppSurface.Web",
                        "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                        PackagePublishDecision.Publish,
                        ["ForgeTrust.AppSurface.Core"],
                        webPackagePath)
                ]),
            artifactDirectory,
            manifestPath,
            CancellationToken.None);
        var commandRunner = new RecordingExternalCommandRunner([
            new ExternalCommandResult(0, "pushed", string.Empty),
            new ExternalCommandResult(0, "Package already exists.", string.Empty)
        ]);
        var workflow = new PackagePublishWorkflow(
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj"] = CreateMetadata(
                    "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                    "ForgeTrust.AppSurface.Core"),
                ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                    "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                    "ForgeTrust.AppSurface.Web",
                    projectReferences: [CombineSafeChildPath(_repositoryRoot, "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj")])
            }),
            new PackageArtifactManifestReader(),
            commandRunner,
            new PackagePublishLedgerRenderer());
        var publishLogPath = CombineSafeChildPath(artifactDirectory, "publish.md");
        Environment.SetEnvironmentVariable("PACKAGE_INDEX_TEST_NUGET_API_KEY", "secret");

        try
        {
            var ledger = await workflow.RunAsync(
                new PackagePublishRequest(
                    _repositoryRoot,
                    ManifestPath,
                    artifactDirectory,
                    manifestPath,
                    publishLogPath,
                    "https://api.nuget.org/v3/index.json",
                    "PACKAGE_INDEX_TEST_NUGET_API_KEY"),
                CancellationToken.None);

            Assert.Equal([PackagePublishStatus.Pushed, PackagePublishStatus.DuplicateReported], ledger.Entries.Select(entry => entry.Status).ToArray());
            Assert.EndsWith($"ForgeTrust.AppSurface.Core.{PackageVersion}.nupkg", commandRunner.Requests[0].Arguments[2], StringComparison.Ordinal);
            Assert.EndsWith($"ForgeTrust.AppSurface.Web.{PackageVersion}.nupkg", commandRunner.Requests[1].Arguments[2], StringComparison.Ordinal);
            Assert.All(commandRunner.Requests, request => Assert.Contains("--skip-duplicate", request.Arguments));
            var publishLog = await File.ReadAllTextAsync(publishLogPath);
            Assert.Contains("# NuGet prerelease publish ledger", publishLog, StringComparison.Ordinal);
            Assert.Contains("duplicate-reported", publishLog, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PACKAGE_INDEX_TEST_NUGET_API_KEY", null);
        }
    }

    [Fact]
    public async Task PackagePublishWorkflow_RejectsReadinessBlockedPackageBeforeReadingOrPushingArtifacts()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                release_status: public_preview
                commercial_status: commercial_ready
                release_notes_path: releases/unreleased.md
                order: 5
                use_when: Host an AppSurface web application.
                includes: Web hosting.
                does_not_include: Aspire profile testing.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Aspire/ForgeTrust.AppSurface.Aspire.Testing/ForgeTrust.AppSurface.Aspire.Testing.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                release_status: public_preview
                commercial_status: commercial_ready
                release_notes_path: releases/unreleased.md
                readiness_blocker: "#642"
                order: 10
                use_when: Test typed AppSurface Aspire profiles.
                includes: Typed testing builder.
                does_not_include: Native AppHost replacement.
                start_here_path: Aspire/ForgeTrust.AppSurface.Aspire.Testing/README.md
            """);
        const string projectPath = "Aspire/ForgeTrust.AppSurface.Aspire.Testing/ForgeTrust.AppSurface.Aspire.Testing.csproj";
        const string webProjectPath = "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj";
        await WriteFileAsync(projectPath, "<Project />");
        await WriteFileAsync(webProjectPath, "<Project />");
        await WriteFileAsync("Aspire/ForgeTrust.AppSurface.Aspire.Testing/README.md", "# Aspire Testing");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("releases/unreleased.md", "# Unreleased");
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var commandRunner = new RecordingExternalCommandRunner([]);
        var workflow = new PackagePublishWorkflow(
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                [projectPath] = CreateMetadata(projectPath, "ForgeTrust.AppSurface.Aspire.Testing"),
                [webProjectPath] = CreateMetadata(webProjectPath, "ForgeTrust.AppSurface.Web")
            }),
            new PackageArtifactManifestReader(),
            commandRunner,
            new PackagePublishLedgerRenderer());
        var previousApiKey = Environment.GetEnvironmentVariable("PACKAGE_INDEX_TEST_NUGET_API_KEY");
        Environment.SetEnvironmentVariable("PACKAGE_INDEX_TEST_NUGET_API_KEY", null);

        try
        {
            var error = await Assert.ThrowsAsync<PackageIndexException>(() => workflow.RunAsync(
                new PackagePublishRequest(
                    _repositoryRoot,
                    ManifestPath,
                    artifactDirectory,
                    CombineSafeChildPath(artifactDirectory, "missing-package-artifact-manifest.json"),
                    CombineSafeChildPath(artifactDirectory, "publish.md"),
                    "https://api.nuget.org/v3/index.json",
                    "PACKAGE_INDEX_TEST_NUGET_API_KEY"),
                CancellationToken.None));

            Assert.Contains("ForgeTrust.AppSurface.Aspire.Testing (#642)", error.Message, StringComparison.Ordinal);
            Assert.Contains("readiness_blocker", error.Message, StringComparison.Ordinal);
            Assert.Empty(commandRunner.Requests);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PACKAGE_INDEX_TEST_NUGET_API_KEY", previousApiKey);
        }
    }

    [Fact]
    public async Task PackagePublishWorkflow_StopsAfterFirstPublishFailure()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Core.
                includes: Core.
                does_not_include: Web.
                start_here_path: ForgeTrust.AppSurface.Core/README.md
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 20
                use_when: Web.
                includes: Web.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
            """);
        await WriteFileAsync("ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", "<Project />");
        await WriteFileAsync("ForgeTrust.AppSurface.Core/README.md", "# Core");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var corePackagePath = CombineSafeChildPath(artifactDirectory, $"ForgeTrust.AppSurface.Core.{PackageVersion}.nupkg");
        var webPackagePath = CombineSafeChildPath(artifactDirectory, $"ForgeTrust.AppSurface.Web.{PackageVersion}.nupkg");
        await File.WriteAllTextAsync(corePackagePath, "core", Encoding.UTF8);
        await File.WriteAllTextAsync(webPackagePath, "web", Encoding.UTF8);
        var manifestPath = CombineSafeChildPath(artifactDirectory, "package-artifact-manifest.json");
        await new PackageArtifactManifestWriter().WriteAsync(
            new PackageArtifactValidationReport(
                PackageVersion,
                [
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Core", "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", PackagePublishDecision.Publish, [], corePackagePath),
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Web", "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", PackagePublishDecision.Publish, [], webPackagePath)
                ]),
            artifactDirectory,
            manifestPath,
            CancellationToken.None);
        var commandRunner = new RecordingExternalCommandRunner([
            new ExternalCommandResult(1, string.Empty, "nuget outage")
        ]);
        var workflow = new PackagePublishWorkflow(
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj"] = CreateMetadata("ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", "ForgeTrust.AppSurface.Core"),
                ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "ForgeTrust.AppSurface.Web")
            }),
            new PackageArtifactManifestReader(),
            commandRunner,
            new PackagePublishLedgerRenderer());
        Environment.SetEnvironmentVariable("PACKAGE_INDEX_TEST_NUGET_API_KEY", "secret");

        try
        {
            var ledger = await workflow.RunAsync(
                new PackagePublishRequest(
                    _repositoryRoot,
                    ManifestPath,
                    artifactDirectory,
                    manifestPath,
                    CombineSafeChildPath(artifactDirectory, "publish.md"),
                    "https://api.nuget.org/v3/index.json",
                    "PACKAGE_INDEX_TEST_NUGET_API_KEY"),
                CancellationToken.None);

            Assert.Equal([PackagePublishStatus.Failed, PackagePublishStatus.SkippedAfterFailure], ledger.Entries.Select(entry => entry.Status).ToArray());
            Assert.Single(commandRunner.Requests);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PACKAGE_INDEX_TEST_NUGET_API_KEY", null);
        }
    }

    [Fact]
    public async Task PackagePublishWorkflow_RedactsSecretsAndPersistsLedgerAfterEachAttempt()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Core.
                includes: Core.
                does_not_include: Web.
                start_here_path: ForgeTrust.AppSurface.Core/README.md
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 20
                use_when: Web.
                includes: Web.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
            """);
        await WriteFileAsync("ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", "<Project />");
        await WriteFileAsync("ForgeTrust.AppSurface.Core/README.md", "# Core");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var corePackagePath = CombineSafeChildPath(artifactDirectory, $"ForgeTrust.AppSurface.Core.{PackageVersion}.nupkg");
        var webPackagePath = CombineSafeChildPath(artifactDirectory, $"ForgeTrust.AppSurface.Web.{PackageVersion}.nupkg");
        await File.WriteAllTextAsync(corePackagePath, "core", Encoding.UTF8);
        await File.WriteAllTextAsync(webPackagePath, "web", Encoding.UTF8);
        var manifestPath = CombineSafeChildPath(artifactDirectory, "package-artifact-manifest.json");
        await new PackageArtifactManifestWriter().WriteAsync(
            new PackageArtifactValidationReport(
                PackageVersion,
                [
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Core", "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", PackagePublishDecision.Publish, [], corePackagePath),
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Web", "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", PackagePublishDecision.Publish, [], webPackagePath)
                ]),
            artifactDirectory,
            manifestPath,
            CancellationToken.None);
        var publishLogPath = CombineSafeChildPath(artifactDirectory, "publish.md");
        var commandRunner = new RecordingExternalCommandRunner([
            new ExternalCommandResult(0, "api-key: super-secret-token", "pushed super-secret-token"),
            new InvalidOperationException("runner crashed")
        ]);
        var workflow = new PackagePublishWorkflow(
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj"] = CreateMetadata("ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", "ForgeTrust.AppSurface.Core"),
                ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "ForgeTrust.AppSurface.Web")
            }),
            new PackageArtifactManifestReader(),
            commandRunner,
            new PackagePublishLedgerRenderer());
        Environment.SetEnvironmentVariable("PACKAGE_INDEX_TEST_NUGET_API_KEY", "super-secret-token");

        try
        {
            var ledger = await workflow.RunAsync(
                new PackagePublishRequest(
                    _repositoryRoot,
                    ManifestPath,
                    artifactDirectory,
                    manifestPath,
                    publishLogPath,
                    "https://api.nuget.org/v3/index.json",
                    "PACKAGE_INDEX_TEST_NUGET_API_KEY"),
                CancellationToken.None);

            Assert.Equal([PackagePublishStatus.Pushed, PackagePublishStatus.Failed], ledger.Entries.Select(entry => entry.Status).ToArray());
            var ledgerMarkdown = await File.ReadAllTextAsync(publishLogPath);
            Assert.Contains("ForgeTrust.AppSurface.Core", ledgerMarkdown, StringComparison.Ordinal);
            Assert.Contains("runner crashed", ledgerMarkdown, StringComparison.Ordinal);
            Assert.DoesNotContain("super-secret-token", ledgerMarkdown, StringComparison.Ordinal);
            Assert.Contains("[redacted]", ledgerMarkdown, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PACKAGE_INDEX_TEST_NUGET_API_KEY", null);
        }
    }

    [Fact]
    public async Task PackageSmokeInstallWorkflow_RestoresPublicPackagesWithRetryAndIsolatedConfig()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj
                product_family: appsurface
                classification: support
                publish_decision: support_publish
                order: 10
                note: Core dependency.
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 20
                use_when: Web.
                includes: Web.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 30
                use_when: Config.
                includes: Config.
                does_not_include: Extras.
                start_here_path: Config/ForgeTrust.AppSurface.Config/README.md
            """);
        await WriteFileAsync("ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj", "<Project />");
        await WriteFileAsync("Config/ForgeTrust.AppSurface.Config/README.md", "# Config");
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var packagePath = CombineSafeChildPath(artifactDirectory, $"ForgeTrust.AppSurface.Web.{PackageVersion}.nupkg");
        await File.WriteAllTextAsync(packagePath, "web", Encoding.UTF8);
        var configPackagePath = CombineSafeChildPath(artifactDirectory, $"ForgeTrust.AppSurface.Config.{PackageVersion}.nupkg");
        await File.WriteAllTextAsync(configPackagePath, "config", Encoding.UTF8);
        var supportPackagePath = CombineSafeChildPath(artifactDirectory, $"ForgeTrust.AppSurface.Core.{PackageVersion}.nupkg");
        await File.WriteAllTextAsync(supportPackagePath, "core", Encoding.UTF8);
        var manifestPath = CombineSafeChildPath(artifactDirectory, "package-artifact-manifest.json");
        await new PackageArtifactManifestWriter().WriteAsync(
            new PackageArtifactValidationReport(
                PackageVersion,
                [
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Core", "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", PackagePublishDecision.SupportPublish, [], supportPackagePath),
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Web", "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", PackagePublishDecision.Publish, [], packagePath),
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Config", "Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj", PackagePublishDecision.Publish, [], configPackagePath)
                ]),
            artifactDirectory,
            manifestPath,
            CancellationToken.None);
        var commandRunner = new RecordingExternalCommandRunner([
            new ExternalCommandResult(1, string.Empty, "not indexed yet"),
            new ExternalCommandResult(0, "restored", string.Empty)
        ]);
        var delays = new List<TimeSpan>();
        var workflow = new PackageSmokeInstallWorkflow(
            new PackageArtifactManifestReader(),
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj"] = CreateMetadata("ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj", "ForgeTrust.AppSurface.Core"),
                ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "ForgeTrust.AppSurface.Web"),
                ["Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj"] = CreateMetadata("Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj", "ForgeTrust.AppSurface.Config")
            }),
            commandRunner,
            new PackageSmokeInstallReportRenderer(),
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });
        var workDirectory = CombineSafeChildPath(_repositoryRoot, "smoke");

        var report = await workflow.RunAsync(
            new PackageSmokeInstallRequest(
                _repositoryRoot,
                ManifestPath,
                manifestPath,
                workDirectory,
                CombineSafeChildPath(workDirectory, "smoke.md"),
                "https://api.nuget.org/v3/index.json"),
            CancellationToken.None);

        Assert.Equal(["ForgeTrust.AppSurface.Core", "ForgeTrust.AppSurface.Web", "ForgeTrust.AppSurface.Config"], report.Entries.Select(entry => entry.PackageId).ToArray());
        Assert.All(report.Entries, entry => Assert.Equal(PackageSmokeInstallStatus.Restored, entry.Status));
        Assert.Equal(2, commandRunner.Requests.Count);
        Assert.Single(delays);
        Assert.True(File.Exists(CombineSafeChildPath(workDirectory, "NuGet.config")));
        Assert.Contains("<clear />", await File.ReadAllTextAsync(CombineSafeChildPath(workDirectory, "NuGet.config")), StringComparison.Ordinal);
        var smokeProject = await File.ReadAllTextAsync(CombineSafeChildPath(workDirectory, "package-restore/Smoke.csproj"));
        Assert.Contains("Include=\"ForgeTrust.AppSurface.Web\"", smokeProject, StringComparison.Ordinal);
        Assert.Contains("Include=\"ForgeTrust.AppSurface.Config\"", smokeProject, StringComparison.Ordinal);
        Assert.Contains("Include=\"ForgeTrust.AppSurface.Core\"", smokeProject, StringComparison.Ordinal);
        Assert.Contains("NUGET_PACKAGES", commandRunner.Requests[0].Environment!.Keys);
    }

    [Fact]
    public async Task PackageSmokeInstallWorkflow_MarksAllPackagesFailedWhenAggregateRestoreFails()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Web.
                includes: Web.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 20
                use_when: Config.
                includes: Config.
                does_not_include: Extras.
                start_here_path: Config/ForgeTrust.AppSurface.Config/README.md
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj", "<Project />");
        await WriteFileAsync("Config/ForgeTrust.AppSurface.Config/README.md", "# Config");
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var webPackagePath = CombineSafeChildPath(artifactDirectory, $"ForgeTrust.AppSurface.Web.{PackageVersion}.nupkg");
        await File.WriteAllTextAsync(webPackagePath, "web", Encoding.UTF8);
        var configPackagePath = CombineSafeChildPath(artifactDirectory, $"ForgeTrust.AppSurface.Config.{PackageVersion}.nupkg");
        await File.WriteAllTextAsync(configPackagePath, "config", Encoding.UTF8);
        var manifestPath = CombineSafeChildPath(artifactDirectory, "package-artifact-manifest.json");
        await new PackageArtifactManifestWriter().WriteAsync(
            new PackageArtifactValidationReport(
                PackageVersion,
                [
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Web", "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", PackagePublishDecision.Publish, [], webPackagePath),
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Config", "Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj", PackagePublishDecision.Publish, [], configPackagePath)
                ]),
            artifactDirectory,
            manifestPath,
            CancellationToken.None);
        var restoreFailure = new ExternalCommandResult(1, string.Empty, "restore failed");
        var commandRunner = new RecordingExternalCommandRunner([
            restoreFailure,
            restoreFailure,
            restoreFailure,
            restoreFailure,
            restoreFailure
        ]);
        var delays = new List<TimeSpan>();
        var workflow = new PackageSmokeInstallWorkflow(
            new PackageArtifactManifestReader(),
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "ForgeTrust.AppSurface.Web"),
                ["Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj"] = CreateMetadata("Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj", "ForgeTrust.AppSurface.Config")
            }),
            commandRunner,
            new PackageSmokeInstallReportRenderer(),
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        var workDirectory = CombineSafeChildPath(_repositoryRoot, "smoke");

        var report = await workflow.RunAsync(
            new PackageSmokeInstallRequest(
                _repositoryRoot,
                ManifestPath,
                manifestPath,
                workDirectory,
                CombineSafeChildPath(workDirectory, "report.md"),
                "https://api.nuget.org/v3/index.json"),
            CancellationToken.None);

        Assert.Equal(5, commandRunner.Requests.Count);
        Assert.Equal(4, delays.Count);
        Assert.All(report.Entries, entry =>
        {
            Assert.Equal(PackageSmokeInstallStatus.Failed, entry.Status);
            Assert.Contains("restore failed", entry.Output, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task PackageSmokeInstallWorkflow_RunsToolSmokeWhenAggregateRestoreFails()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Web.
                includes: Web.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 20
                use_when: Tool.
                includes: CLI command.
                does_not_include: Runtime packages.
                start_here_path: Cli/ForgeTrust.AppSurface.Cli/README.md
                tool_command_name: appsurface
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj", "<Project />");
        await WriteFileAsync("Cli/ForgeTrust.AppSurface.Cli/README.md", "# CLI");
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var webPackagePath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Web"));
        var cliPackagePath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(webPackagePath, "web", Encoding.UTF8);
        await File.WriteAllTextAsync(cliPackagePath, "cli", Encoding.UTF8);
        var manifestPath = CombineSafeChildPath(artifactDirectory, "package-artifact-manifest.json");
        await new PackageArtifactManifestWriter().WriteAsync(
            new PackageArtifactValidationReport(
                PackageVersion,
                [
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Web", "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", PackagePublishDecision.Publish, [], webPackagePath),
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Cli", "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj", PackagePublishDecision.Publish, [], cliPackagePath, IsTool: true, ToolCommandName: "appsurface")
                ]),
            artifactDirectory,
            manifestPath,
            CancellationToken.None);
        var restoreFailure = new ExternalCommandResult(1, string.Empty, "restore failed");
        var commandRunner = new RecordingExternalCommandRunner([
            restoreFailure,
            restoreFailure,
            restoreFailure,
            restoreFailure,
            restoreFailure,
            new ExternalCommandResult(0, "installed", string.Empty),
            new ExternalCommandResult(0, "USAGE\nappsurface [command]", string.Empty),
            new ExternalCommandResult(0, PackageVersion, string.Empty)
        ]);
        var delays = new List<TimeSpan>();
        var workflow = new PackageSmokeInstallWorkflow(
            new PackageArtifactManifestReader(),
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "ForgeTrust.AppSurface.Web"),
                ["Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj"] = CreateMetadata("Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj", "ForgeTrust.AppSurface.Cli", isTool: true)
            }),
            commandRunner,
            new PackageSmokeInstallReportRenderer(),
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });
        var workDirectory = CombineSafeChildPath(_repositoryRoot, "smoke");

        var report = await workflow.RunAsync(
            new PackageSmokeInstallRequest(
                _repositoryRoot,
                ManifestPath,
                manifestPath,
                workDirectory,
                CombineSafeChildPath(workDirectory, "smoke.md"),
                "https://api.nuget.org/v3/index.json"),
            CancellationToken.None);

        var packageEntry = Assert.Single(report.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Web");
        Assert.Equal(PackageSmokeInstallStatus.Failed, packageEntry.Status);
        Assert.Contains("restore failed", packageEntry.Output, StringComparison.Ordinal);
        var toolEntry = Assert.Single(report.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Cli");
        Assert.Equal(PackageSmokeInstallStatus.Restored, toolEntry.Status);
        Assert.Contains("installed", toolEntry.Output, StringComparison.Ordinal);
        Assert.Equal(4, delays.Count);
        Assert.Equal(
            ["dotnet restore", "dotnet restore", "dotnet restore", "dotnet restore", "dotnet restore", "dotnet tool install", "dotnet tool run", "dotnet tool run"],
            commandRunner.Requests.Select(request => request.OperationName).ToArray());
    }

    [Theory]
    [InlineData("USAGE\nappsurface [command]")]
    [InlineData("USAGE\nappsurface.exe [command]")]
    public async Task PackageSmokeInstallWorkflow_InstallsToolAndVerifiesVersionCommand(string helpOutput)
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Web.
                includes: Web.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 20
                use_when: Tool.
                includes: CLI command.
                does_not_include: Runtime packages.
                start_here_path: Cli/ForgeTrust.AppSurface.Cli/README.md
                tool_command_name: appsurface
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj", "<Project />");
        await WriteFileAsync("Cli/ForgeTrust.AppSurface.Cli/README.md", "# CLI");
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var webPackagePath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Web"));
        var cliPackagePath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(webPackagePath, "web", Encoding.UTF8);
        await File.WriteAllTextAsync(cliPackagePath, "cli", Encoding.UTF8);
        var manifestPath = CombineSafeChildPath(artifactDirectory, "package-artifact-manifest.json");
        await new PackageArtifactManifestWriter().WriteAsync(
            new PackageArtifactValidationReport(
                PackageVersion,
                [
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Web", "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", PackagePublishDecision.Publish, [], webPackagePath),
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Cli", "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj", PackagePublishDecision.Publish, [], cliPackagePath, IsTool: true, ToolCommandName: "appsurface")
                ]),
            artifactDirectory,
            manifestPath,
            CancellationToken.None);
        var commandRunner = new RecordingExternalCommandRunner([
            new ExternalCommandResult(0, "restored", string.Empty),
            new ExternalCommandResult(0, "installed", string.Empty),
            new ExternalCommandResult(0, helpOutput, string.Empty),
            new ExternalCommandResult(0, PackageVersion, string.Empty)
        ]);
        var workflow = new PackageSmokeInstallWorkflow(
            new PackageArtifactManifestReader(),
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "ForgeTrust.AppSurface.Web"),
                ["Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj"] = CreateMetadata("Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj", "ForgeTrust.AppSurface.Cli", isTool: true)
            }),
            commandRunner,
            new PackageSmokeInstallReportRenderer(),
            (_, _) => Task.CompletedTask);
        var workDirectory = CombineSafeChildPath(_repositoryRoot, "smoke");
        var stalePackageRestoreFile = CombineSafeChildPath(
            CombineSafeChildPath(workDirectory, "package-restore"),
            "stale.txt");
        var staleToolWorkFile = CombineSafeChildPath(
            CombineSafeChildPath(workDirectory, "ForgeTrust.AppSurface.Cli"),
            "stale.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(stalePackageRestoreFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(staleToolWorkFile)!);
        await File.WriteAllTextAsync(stalePackageRestoreFile, "stale", Encoding.UTF8);
        await File.WriteAllTextAsync(staleToolWorkFile, "stale", Encoding.UTF8);

        var report = await workflow.RunAsync(
            new PackageSmokeInstallRequest(
                _repositoryRoot,
                ManifestPath,
                manifestPath,
                workDirectory,
                CombineSafeChildPath(workDirectory, "smoke.md"),
                "https://api.nuget.org/v3/index.json"),
            CancellationToken.None);

        var toolEntry = Assert.Single(report.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Cli");
        Assert.Equal(PackageSmokeInstallStatus.Restored, toolEntry.Status);
        Assert.False(File.Exists(stalePackageRestoreFile));
        Assert.False(File.Exists(staleToolWorkFile));
        var toolRunRequests = commandRunner.Requests.Where(request => request.OperationName == "dotnet tool run").ToArray();
        Assert.Collection(
            toolRunRequests,
            helpRequest =>
            {
                Assert.Contains("appsurface", Path.GetFileName(helpRequest.FileName), StringComparison.OrdinalIgnoreCase);
                Assert.Equal(["--help"], helpRequest.Arguments);
            },
            versionRequest =>
            {
                Assert.Contains("appsurface", Path.GetFileName(versionRequest.FileName), StringComparison.OrdinalIgnoreCase);
                Assert.Equal(["--version"], versionRequest.Arguments);
            });
    }

    [Fact]
    public async Task PackageSmokeInstallWorkflow_FailsToolSmokeWhenHelpOutputDoesNotNameCommand()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Web.
                includes: Web.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 20
                use_when: Tool.
                includes: CLI command.
                does_not_include: Runtime packages.
                start_here_path: Cli/ForgeTrust.AppSurface.Cli/README.md
                tool_command_name: appsurface
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj", "<Project />");
        await WriteFileAsync("Cli/ForgeTrust.AppSurface.Cli/README.md", "# CLI");
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var webPackagePath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Web"));
        var cliPackagePath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(webPackagePath, "web", Encoding.UTF8);
        await File.WriteAllTextAsync(cliPackagePath, "cli", Encoding.UTF8);
        var manifestPath = CombineSafeChildPath(artifactDirectory, "package-artifact-manifest.json");
        await new PackageArtifactManifestWriter().WriteAsync(
            new PackageArtifactValidationReport(
                PackageVersion,
                [
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Web", "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", PackagePublishDecision.Publish, [], webPackagePath),
                    new PackageArtifactValidationReportEntry("ForgeTrust.AppSurface.Cli", "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj", PackagePublishDecision.Publish, [], cliPackagePath, IsTool: true, ToolCommandName: "appsurface")
                ]),
            artifactDirectory,
            manifestPath,
            CancellationToken.None);
        var commandRunner = new RecordingExternalCommandRunner([
            new ExternalCommandResult(0, "restored", string.Empty),
            new ExternalCommandResult(0, "installed", string.Empty),
            new ExternalCommandResult(0, "USAGE\ndotnet ForgeTrust.AppSurface.Cli.dll [command]", string.Empty)
        ]);
        var workflow = new PackageSmokeInstallWorkflow(
            new PackageArtifactManifestReader(),
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "ForgeTrust.AppSurface.Web"),
                ["Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj"] = CreateMetadata("Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj", "ForgeTrust.AppSurface.Cli", isTool: true)
            }),
            commandRunner,
            new PackageSmokeInstallReportRenderer(),
            (_, _) => Task.CompletedTask);

        var report = await workflow.RunAsync(
            new PackageSmokeInstallRequest(
                _repositoryRoot,
                ManifestPath,
                manifestPath,
                CombineSafeChildPath(_repositoryRoot, "smoke"),
                CombineSafeChildPath(CombineSafeChildPath(_repositoryRoot, "smoke"), "smoke.md"),
                "https://api.nuget.org/v3/index.json"),
            CancellationToken.None);

        var toolEntry = Assert.Single(report.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Cli");
        Assert.Equal(PackageSmokeInstallStatus.Failed, toolEntry.Status);
        Assert.Contains("did not include the command name", toolEntry.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackageSmokeInstallWorkflow_FailsToolSmokeWhenInstallFails()
    {
        var installFailure = new ExternalCommandResult(1, string.Empty, "install failed");
        var (report, commandRunner) = await RunToolOnlySmokeWorkflowAsync(
            new ExternalCommandResult(0, "web restored", string.Empty),
            installFailure,
            installFailure,
            installFailure,
            installFailure,
            installFailure);

        var toolEntry = Assert.Single(report.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Cli");
        Assert.Equal(PackageSmokeInstallStatus.Failed, toolEntry.Status);
        Assert.Equal(1, toolEntry.ExitCode);
        Assert.Contains("install failed", toolEntry.Output, StringComparison.Ordinal);
        Assert.Equal(6, commandRunner.Requests.Count);
        Assert.Equal("dotnet restore", commandRunner.Requests[0].OperationName);
        Assert.All(commandRunner.Requests.Skip(1), request => Assert.Equal("dotnet tool install", request.OperationName));
    }

    [Fact]
    public async Task PackageSmokeInstallWorkflow_FailsToolSmokeWhenHelpCommandFails()
    {
        var (report, commandRunner) = await RunToolOnlySmokeWorkflowAsync(
            new ExternalCommandResult(0, "web restored", string.Empty),
            new ExternalCommandResult(0, "installed", string.Empty),
            new ExternalCommandResult(2, string.Empty, "help failed"));

        var toolEntry = Assert.Single(report.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Cli");
        Assert.Equal(PackageSmokeInstallStatus.Failed, toolEntry.Status);
        Assert.Equal(2, toolEntry.ExitCode);
        Assert.Contains("installed", toolEntry.Output, StringComparison.Ordinal);
        Assert.Contains("help failed", toolEntry.Output, StringComparison.Ordinal);
        Assert.Equal(["dotnet restore", "dotnet tool install", "dotnet tool run"], commandRunner.Requests.Select(request => request.OperationName).ToArray());
    }

    [Fact]
    public async Task PackageSmokeInstallWorkflow_FailsToolSmokeWhenHelpCommandWritesStderr()
    {
        var (report, commandRunner) = await RunToolOnlySmokeWorkflowAsync(
            new ExternalCommandResult(0, "web restored", string.Empty),
            new ExternalCommandResult(0, "installed", string.Empty),
            new ExternalCommandResult(0, "USAGE\nappsurface [command]", "lifecycle noise"));

        var toolEntry = Assert.Single(report.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Cli");
        Assert.Equal(PackageSmokeInstallStatus.Failed, toolEntry.Status);
        Assert.Equal(1, toolEntry.ExitCode);
        Assert.Contains("completed but also wrote to stderr", toolEntry.Output, StringComparison.Ordinal);
        Assert.Contains("lifecycle noise", toolEntry.Output, StringComparison.Ordinal);
        Assert.Equal(["dotnet restore", "dotnet tool install", "dotnet tool run"], commandRunner.Requests.Select(request => request.OperationName).ToArray());
    }

    [Theory]
    [InlineData("v0.0.0-ci.42")]
    [InlineData("0.0.0")]
    [InlineData("0.0.0-ci.42+abc123")]
    [InlineData("USAGE\nappsurface [command]")]
    public async Task PackageSmokeInstallWorkflow_FailsToolSmokeWhenVersionOutputDoesNotMatchPackageVersion(string versionOutput)
    {
        var (report, commandRunner) = await RunToolOnlySmokeWorkflowAsync(
            new ExternalCommandResult(0, "web restored", string.Empty),
            new ExternalCommandResult(0, "installed", string.Empty),
            new ExternalCommandResult(0, "USAGE\nappsurface [command]", string.Empty),
            new ExternalCommandResult(0, versionOutput, string.Empty));

        var toolEntry = Assert.Single(report.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Cli");
        Assert.Equal(PackageSmokeInstallStatus.Failed, toolEntry.Status);
        Assert.Equal(1, toolEntry.ExitCode);
        Assert.Contains($"expected installed tool version '{PackageVersion}'", toolEntry.Output, StringComparison.Ordinal);
        Assert.Contains(versionOutput.Trim(), toolEntry.Output, StringComparison.Ordinal);
        Assert.Equal(["dotnet restore", "dotnet tool install", "dotnet tool run", "dotnet tool run"], commandRunner.Requests.Select(request => request.OperationName).ToArray());
    }

    [Fact]
    public async Task PackageSmokeInstallWorkflow_FailsToolSmokeWhenVersionCommandFails()
    {
        var (report, commandRunner) = await RunToolOnlySmokeWorkflowAsync(
            new ExternalCommandResult(0, "web restored", string.Empty),
            new ExternalCommandResult(0, "installed", string.Empty),
            new ExternalCommandResult(0, "USAGE\nappsurface [command]", string.Empty),
            new ExternalCommandResult(2, string.Empty, "version failed"));

        var toolEntry = Assert.Single(report.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Cli");
        Assert.Equal(PackageSmokeInstallStatus.Failed, toolEntry.Status);
        Assert.Equal(2, toolEntry.ExitCode);
        Assert.Contains("version failed", toolEntry.Output, StringComparison.Ordinal);
        Assert.Equal(["dotnet restore", "dotnet tool install", "dotnet tool run", "dotnet tool run"], commandRunner.Requests.Select(request => request.OperationName).ToArray());
    }

    [Fact]
    public async Task PackageSmokeInstallWorkflow_FailsToolSmokeWhenVersionCommandWritesStderr()
    {
        var (report, commandRunner) = await RunToolOnlySmokeWorkflowAsync(
            new ExternalCommandResult(0, "web restored", string.Empty),
            new ExternalCommandResult(0, "installed", string.Empty),
            new ExternalCommandResult(0, "USAGE\nappsurface [command]", string.Empty),
            new ExternalCommandResult(0, PackageVersion, "lifecycle noise"));

        var toolEntry = Assert.Single(report.Entries, entry => entry.PackageId == "ForgeTrust.AppSurface.Cli");
        Assert.Equal(PackageSmokeInstallStatus.Failed, toolEntry.Status);
        Assert.Equal(1, toolEntry.ExitCode);
        Assert.Contains("also wrote to stderr", toolEntry.Output, StringComparison.Ordinal);
        Assert.Contains("lifecycle noise", toolEntry.Output, StringComparison.Ordinal);
        Assert.Equal(["dotnet restore", "dotnet tool install", "dotnet tool run", "dotnet tool run"], commandRunner.Requests.Select(request => request.OperationName).ToArray());
    }

    [Fact]
    public void PackageSmokeInstallWorkflow_ResolveToolShimPathUsesToolDirectory()
    {
        var toolPath = CombineSafeChildPath(_repositoryRoot, "tools");
        var expectedShimName = OperatingSystem.IsWindows() ? "appsurface.exe" : "appsurface";

        var shimPath = PackageSmokeInstallWorkflow.ResolveToolShimPath(toolPath, "appsurface");

        Assert.Equal(CombineSafeChildPath(toolPath, expectedShimName), shimPath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../appsurface")]
    [InlineData(".")]
    [InlineData("app surface")]
    public void PackageSmokeInstallWorkflow_ResolveToolShimPathRejectsInvalidCommandName(string commandName)
    {
        var error = Assert.Throws<ArgumentException>(
            () => PackageSmokeInstallWorkflow.ResolveToolShimPath(CombineSafeChildPath(_repositoryRoot, "tools"), commandName));

        Assert.Equal("commandName", error.ParamName);
    }

    [Fact]
    public void CombineSafeChildPath_RejectsTraversalOutsideDirectory()
    {
        var error = Assert.Throws<ArgumentException>(
            () => CombineSafeChildPath(_repositoryRoot, "../outside.txt"));

        Assert.Equal("childPath", error.ParamName);
        Assert.Contains("escapes", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackageSmokeInstallWorkflow_RejectsManifestThatDoesNotMatchPackagePlan()
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Web.
                includes: Web.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var packagePath = CombineSafeChildPath(artifactDirectory, $"ForgeTrust.AppSurface.Web.{PackageVersion}.nupkg");
        await File.WriteAllTextAsync(packagePath, "web", Encoding.UTF8);
        var manifestPath = CombineSafeChildPath(artifactDirectory, "package-artifact-manifest.json");
        await new PackageArtifactManifestWriter().WriteAsync(
            new PackageArtifactValidationReport(
                PackageVersion,
                [
                    new PackageArtifactValidationReportEntry(
                        "ForgeTrust.AppSurface.Web\"><PackageReference Include=\"Bad",
                        "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                        PackagePublishDecision.Publish,
                        [],
                        packagePath)
                ]),
            artifactDirectory,
            manifestPath,
            CancellationToken.None);
        var workflow = new PackageSmokeInstallWorkflow(
            new PackageArtifactManifestReader(),
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "ForgeTrust.AppSurface.Web")
            }),
            new RecordingExternalCommandRunner([]),
            new PackageSmokeInstallReportRenderer(),
            (_, _) => Task.CompletedTask);

        var error = await Assert.ThrowsAsync<PackageIndexException>(
            () => workflow.RunAsync(
                new PackageSmokeInstallRequest(
                    _repositoryRoot,
                    ManifestPath,
                    manifestPath,
                    CombineSafeChildPath(_repositoryRoot, "smoke"),
                    CombineSafeChildPath(_repositoryRoot, "smoke/report.md"),
                    "https://api.nuget.org/v3/index.json"),
                CancellationToken.None));

        Assert.Contains("does not match package plan", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageArtifactManifestPlanValidator_RejectsToolCommandMismatch()
    {
        var plan = new PackagePublishPlan([
            new PackagePublishPlanEntry(
                "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                "ForgeTrust.AppSurface.Cli",
                PackagePublishDecision.Publish,
                [],
                IsTool: true,
                ToolCommandName: "appsurface")
        ]);
        var manifest = new PackageArtifactManifest(
            1,
            PackageVersion,
            DateTimeOffset.UnixEpoch,
            [
                new PackageArtifactManifestEntry(
                    "ForgeTrust.AppSurface.Cli",
                    "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                    "publish",
                    $"ForgeTrust.AppSurface.Cli.{PackageVersion}.nupkg",
                    "abc",
                    IsTool: true,
                    ToolCommandName: "wrong")
            ]);

        var error = Assert.Throws<PackageIndexException>(
            () => PackageArtifactManifestPlanValidator.Validate(plan, manifest, _repositoryRoot));

        Assert.Contains("does not match package plan", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(PackageSmokeInstallReport Report, RecordingExternalCommandRunner CommandRunner)> RunToolOnlySmokeWorkflowAsync(
        params object[] commandResults)
    {
        await WriteFileAsync("packages/package-index.yml",
            """
            packages:
              - project: Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 10
                use_when: Web.
                includes: Web.
                does_not_include: Extras.
                start_here_path: Web/ForgeTrust.AppSurface.Web/README.md
              - project: Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj
                product_family: appsurface
                classification: public
                publish_decision: publish
                order: 20
                use_when: Tool.
                includes: CLI command.
                does_not_include: Runtime packages.
                start_here_path: Cli/ForgeTrust.AppSurface.Cli/README.md
                tool_command_name: appsurface
            """);
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj", "<Project />");
        await WriteFileAsync("Web/ForgeTrust.AppSurface.Web/README.md", "# Web");
        await WriteFileAsync("Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj", "<Project />");
        await WriteFileAsync("Cli/ForgeTrust.AppSurface.Cli/README.md", "# CLI");
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var webPackagePath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Web"));
        var cliPackagePath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName("ForgeTrust.AppSurface.Cli"));
        await File.WriteAllTextAsync(webPackagePath, "web", Encoding.UTF8);
        await File.WriteAllTextAsync(cliPackagePath, "cli", Encoding.UTF8);
        var manifestPath = CombineSafeChildPath(artifactDirectory, "package-artifact-manifest.json");
        await new PackageArtifactManifestWriter().WriteAsync(
            new PackageArtifactValidationReport(
                PackageVersion,
                [
                    new PackageArtifactValidationReportEntry(
                        "ForgeTrust.AppSurface.Web",
                        "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                        PackagePublishDecision.Publish,
                        [],
                        webPackagePath),
                    new PackageArtifactValidationReportEntry(
                        "ForgeTrust.AppSurface.Cli",
                        "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                        PackagePublishDecision.Publish,
                        [],
                        cliPackagePath,
                        IsTool: true,
                        ToolCommandName: "appsurface")
                ]),
            artifactDirectory,
            manifestPath,
            CancellationToken.None);
        var commandRunner = new RecordingExternalCommandRunner(commandResults);
        var workflow = new PackageSmokeInstallWorkflow(
            new PackageArtifactManifestReader(),
            CreateResolver(new Dictionary<string, PackageProjectMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj"] = CreateMetadata(
                    "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                    "ForgeTrust.AppSurface.Web"),
                ["Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj"] = CreateMetadata(
                    "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                    "ForgeTrust.AppSurface.Cli",
                    isTool: true)
            }),
            commandRunner,
            new PackageSmokeInstallReportRenderer(),
            (_, _) => Task.CompletedTask);
        var workDirectory = CombineSafeChildPath(_repositoryRoot, "smoke");
        var report = await workflow.RunAsync(
            new PackageSmokeInstallRequest(
                _repositoryRoot,
                ManifestPath,
                manifestPath,
                workDirectory,
                CombineSafeChildPath(workDirectory, "smoke.md"),
                "https://api.nuget.org/v3/index.json"),
            CancellationToken.None);

        return (report, commandRunner);
    }

    private string ManifestPath => CombineSafeChildPath(_repositoryRoot, "packages/package-index.yml");

    private static IReadOnlyDictionary<string, string> EmptyDependencies { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static (string FileName, IReadOnlyList<string> Arguments) CreateShellCommand(string script)
    {
        return OperatingSystem.IsWindows()
            ? ("cmd.exe", ["/c", script])
            : ("/bin/sh", ["-c", script]);
    }

    private static PackagePublishPlan CreatePlan()
    {
        return new PackagePublishPlan([
            new PackagePublishPlanEntry(
                "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                "ForgeTrust.AppSurface.Core",
                PackagePublishDecision.Publish,
                [],
                IsTool: false),
            new PackagePublishPlanEntry(
                "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
                "ForgeTrust.AppSurface.Web",
                PackagePublishDecision.Publish,
                ["ForgeTrust.AppSurface.Core"],
                IsTool: false)
        ]);
    }

    private static PackagePublishPlan CreateSinglePackagePlan(string packageId)
    {
        return new PackagePublishPlan([
            new PackagePublishPlanEntry(
                $"{packageId}/{packageId}.csproj",
                packageId,
                PackagePublishDecision.Publish,
                [],
                IsTool: false)
        ]);
    }

    private static void WritePackage(
        string artifactDirectory,
        string packageId,
        string packageVersion,
        IReadOnlyDictionary<string, string> dependencies,
        bool includeReadme = true,
        bool includeReadmeEntry = true,
        IReadOnlyDictionary<string, string>? assemblyEntries = null,
        string? description = null,
        bool includeNuspec = true,
        bool includeId = true,
        bool includeVersion = true,
        IReadOnlyList<string>? packageTypes = null,
        IReadOnlyDictionary<string, byte[]>? rawEntries = null,
        string? dependencyXml = null,
        IReadOnlyList<string>? toolCommandNames = null,
        string? projectUrl = RequiredPackageProjectUrl,
        string? readmeContent = null)
    {
        var packagePath = CombineSafeChildPath(artifactDirectory, $"{packageId}.{packageVersion}.nupkg");
        using var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create);
        if (includeNuspec)
        {
            var nuspecEntry = archive.CreateEntry($"{packageId}.nuspec");
            using var stream = nuspecEntry.Open();
            using var writer = new StreamWriter(stream, Encoding.UTF8);
            writer.Write(CreateNuspec(
                packageId,
                packageVersion,
                dependencies,
                includeReadme,
                description,
                includeId,
                includeVersion,
                packageTypes,
                dependencyXml,
                projectUrl));
        }

        if (includeReadme && includeReadmeEntry)
        {
            var readmeEntry = archive.CreateEntry("README.md");
            using var readmeStream = readmeEntry.Open();
            using var readmeWriter = new StreamWriter(readmeStream, Encoding.UTF8);
            readmeWriter.Write(readmeContent ?? "# Package");
        }

        if (assemblyEntries is not null)
        {
            foreach (var (entryPath, sourcePath) in assemblyEntries)
            {
                var assemblyEntry = archive.CreateEntry(entryPath);
                using var sourceStream = File.OpenRead(sourcePath);
                using var assemblyStream = assemblyEntry.Open();
                sourceStream.CopyTo(assemblyStream);
            }
        }

        if (rawEntries is not null)
        {
            foreach (var (entryPath, contents) in rawEntries)
            {
                var rawEntry = archive.CreateEntry(entryPath);
                using var rawStream = rawEntry.Open();
                rawStream.Write(contents, 0, contents.Length);
            }
        }

        if (toolCommandNames is not null)
        {
            var settingsEntry = archive.CreateEntry("tools/net10.0/any/DotnetToolSettings.xml");
            using var settingsStream = settingsEntry.Open();
            using var settingsWriter = new StreamWriter(settingsStream, Encoding.UTF8);
            settingsWriter.Write(CreateDotNetToolSettings(toolCommandNames));
        }
    }

    private static Dictionary<string, byte[]> TailwindMainPackageEntries()
    {
        return new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["build/tailwind.release.json"] = Encoding.UTF8.GetBytes(TailwindManifestJson()),
            ["build/tailwind.version"] = Encoding.UTF8.GetBytes("4.1.0"),
            ["build/ForgeTrust.AppSurface.Web.Tailwind.targets"] = Encoding.UTF8.GetBytes("<Project />")
        };
    }

    private const string TailwindAssetsJson = """
        [
          { "rid": "linux-x64", "binaryName": "tailwindcss-linux-x64", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
          { "rid": "linux-arm64", "binaryName": "tailwindcss-linux-arm64", "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" },
          { "rid": "osx-x64", "binaryName": "tailwindcss-macos-x64", "sha256": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc" },
          { "rid": "osx-arm64", "binaryName": "tailwindcss-macos-arm64", "sha256": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd" },
          { "rid": "win-x64", "binaryName": "tailwindcss-windows-x64.exe", "sha256": "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee" }
        ]
        """;

    private static string TailwindManifestJson(
        string schemaVersion = "1",
        string version = "\"4.1.0\"",
        string baseUrl = "\"https://github.com/tailwindlabs/tailwindcss/releases/download/v4.1.0\"",
        string? assets = null)
    {
        return $$"""
            {
              "schemaVersion": {{schemaVersion}},
              "version": {{version}},
              "baseUrl": {{baseUrl}},
              "assets": {{assets ?? TailwindAssetsJson}}
            }
            """;
    }

    private static string CreateNuspec(
        string packageId,
        string packageVersion,
        IReadOnlyDictionary<string, string> dependencies,
        bool includeReadme,
        string? description,
        bool includeId,
        bool includeVersion,
        IReadOnlyList<string>? packageTypes,
        string? dependencyXmlOverride,
        string? projectUrl)
    {
        var dependencyXml = string.Join(
            Environment.NewLine,
            dependencies.Select(pair => $"""        <dependency id="{pair.Key}" version="{pair.Value}" />"""));
        var dependenciesXml = dependencyXmlOverride ?? $$"""
                <dependencies>
                  <group targetFramework="net10.0">
            {{dependencyXml}}
                  </group>
                </dependencies>
            """;
        var readmeXml = includeReadme ? "    <readme>README.md</readme>" : string.Empty;
        var projectUrlXml = string.IsNullOrEmpty(projectUrl) ? string.Empty : $"    <projectUrl>{projectUrl}</projectUrl>";
        var idXml = includeId ? $"    <id>{packageId}</id>" : string.Empty;
        var versionXml = includeVersion ? $"    <version>{packageVersion}</version>" : string.Empty;
        var packageTypesXml = packageTypes is null
            ? string.Empty
            : $$"""
                    <packageTypes>
            {{string.Join(Environment.NewLine, packageTypes.Select(packageType => $"""      <packageType name="{packageType}" />"""))}}
                    </packageTypes>
            """;

        return $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
              <metadata>
            {{idXml}}
            {{versionXml}}
                <authors>Forge Trust</authors>
                <description>{{description ?? $"{packageId} package for AppSurface application composition."}}</description>
                <license type="expression">MIT</license>
            {{projectUrlXml}}
                <repository type="git" url="https://github.com/forge-trust/AppSurface" />
                <tags>appsurface dotnet</tags>
            {{readmeXml}}
            {{packageTypesXml}}
            {{dependenciesXml}}
              </metadata>
            </package>
            """;
    }

    private static string CreateDotNetToolSettings(IReadOnlyList<string> toolCommandNames)
    {
        var commands = string.Join(
            Environment.NewLine,
            toolCommandNames.Select(commandName =>
                $"""      <Command Name="{System.Security.SecurityElement.Escape(commandName)}" EntryPoint="Tool.dll" Runner="dotnet" />"""));

        return $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <DotNetCliTool Version="1">
              <Commands>
            {{commands}}
              </Commands>
            </DotNetCliTool>
            """;
    }

    private static string CreatePackageFileName(string packageId)
    {
        var fileName = $"{packageId}.{PackageVersion}.nupkg";
        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Package file name '{fileName}' must not contain path segments.");
        }

        return fileName;
    }

    private static PackageArtifactValidationReportEntry CreateDocsProofValidationEntry(string artifactPath) =>
        new(
            DocsPackageConsumerProofWorkflow.DocsPackageId,
            "Web/ForgeTrust.AppSurface.Docs/ForgeTrust.AppSurface.Docs.csproj",
            PackagePublishDecision.Publish,
            [],
            artifactPath);

    private static string ValidDocsConsumerLockJson() =>
        $$"""
        {
          "dependencies": {
            "net10.0": {
              "ForgeTrust.AppSurface.Docs": {
                "type": "Direct",
                "resolved": "{{PackageVersion}}",
                "dependencies": {
                  "AngleSharp": "[1.11.3]",
                  "AngleSharp.Css": "[1.6.1]",
                  "HtmlSanitizer": "[11.0.103]"
                }
              }
            }
          }
        }
        """;

    private static string ValidDocsConsumerAssetsJson(bool includeTargets = true)
    {
        var targets = includeTargets
            ? $$"""
                ,
                  "targets": {
                    "net10.0": {
                      "ForgeTrust.AppSurface.Docs/{{PackageVersion}}": {
                        "type": "package",
                        "dependencies": {
                          "AngleSharp": "[1.11.3]",
                          "AngleSharp.Css": "[1.6.1]",
                          "HtmlSanitizer": "[11.0.103]"
                        }
                      }
                    }
                  }
                """
            : string.Empty;
        return $$"""
            {
              "libraries": {
                "ForgeTrust.AppSurface.Docs/{{PackageVersion}}": { "type": "package" },
                "AngleSharp/1.11.3": { "type": "package" },
                "AngleSharp.Css/1.6.1": { "type": "package" },
                "HtmlSanitizer/11.0.103": { "type": "package" }
              }{{targets}}
            }
            """;
    }

    private async Task<(DocsPackageConsumerProofRequest Request, PackageArtifactValidationReport ValidationReport)> CreateDocsProofFixtureAsync(
        string proofDirectoryName)
    {
        var artifactDirectory = CombineSafeChildPath(_repositoryRoot, "artifacts");
        Directory.CreateDirectory(artifactDirectory);
        var artifactPath = CombineSafeChildPath(artifactDirectory, CreatePackageFileName(DocsPackageConsumerProofWorkflow.DocsPackageId));
        await File.WriteAllTextAsync(artifactPath, "docs package", Encoding.UTF8);
        await WriteFileAsync(
            "Web/ForgeTrust.AppSurface.Docs/packages.lock.json",
            """
            {
              "version": 2,
              "dependencies": {
                "net10.0": {
                  "AngleSharp": { "type": "Direct", "resolved": "1.11.3" },
                  "AngleSharp.Css": { "type": "Direct", "resolved": "1.6.1" },
                  "HtmlSanitizer": { "type": "Direct", "resolved": "11.0.103" }
                }
              }
            }
            """);
        await WriteFileAsync(
            "ForgeTrust.AppSurface.Core/packages.lock.json",
            """
            {
              "version": 2,
              "dependencies": {
                "net10.0": {
                  "Microsoft.Extensions.Options": { "type": "Transitive", "resolved": "10.0.8" }
                }
              }
            }
            """);
        var validationReport = new PackageArtifactValidationReport(
            PackageVersion,
            [
                CreateDocsProofValidationEntry(artifactPath) with
                {
                    ExpectedDependencyPackageIds = ["ForgeTrust.AppSurface.Core"]
                },
                new PackageArtifactValidationReportEntry(
                    "ForgeTrust.AppSurface.Core",
                    "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                    PackagePublishDecision.Publish,
                    [],
                    CombineSafeChildPath(artifactDirectory, "ForgeTrust.AppSurface.Core.0.0.0.nupkg"))
            ]);
        var request = new DocsPackageConsumerProofRequest(
            _repositoryRoot,
            artifactDirectory,
            PackageVersion,
            CombineSafeChildPath(artifactDirectory, proofDirectoryName),
            "https://api.nuget.org/v3/index.json");
        return (request, validationReport);
    }

    private static HttpRequestMessage CreateCanaryFixtureRequest(string baseUrl)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{baseUrl}/_appsurface/canaries/package.consumer-proof");
        request.Headers.Add("Authorization", "Bearer package-proof-token");
        request.Headers.Add("X-AppSurface-Canary-Marker", "package-proof-marker");
        return request;
    }

    private static PackageArtifactValidationReport CreateCliProofValidationReport(string cliArtifactPath)
    {
        return new PackageArtifactValidationReport(
            PackageVersion,
            [
                new PackageArtifactValidationReportEntry(
                    "ForgeTrust.AppSurface.Cli",
                    "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                    PackagePublishDecision.Publish,
                    [],
                    cliArtifactPath,
                    IsTool: true,
                    ToolCommandName: "appsurface")
            ]);
    }

    private static PackagePublishPlan CreateCliPublishPlan()
    {
        return new PackagePublishPlan([
            new PackagePublishPlanEntry(
                "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                "ForgeTrust.AppSurface.Cli",
                PackagePublishDecision.Publish,
                [],
                IsTool: false)
        ]);
    }

    private static string CombineSafeChildPath(string directory, string childPath)
    {
        try
        {
            return TestPathUtils.PathUnder(directory, childPath);
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException($"Child path '{childPath}' escapes '{directory}' or is not relative.", nameof(childPath), exception);
        }
    }

    private PackagePublishPlanResolver CreateResolver(IReadOnlyDictionary<string, PackageProjectMetadata> metadataByProject)
    {
        return new PackagePublishPlanResolver(
            new PackageProjectScanner(),
            new FakeMetadataProvider(metadataByProject),
            new PackageManifestLoader());
    }

    private static PackageProjectMetadata CreateMetadata(
        string projectPath,
        string packageId,
        IReadOnlyList<string>? projectReferences = null,
        bool isTool = false)
    {
        return new PackageProjectMetadata(
            projectPath,
            packageId,
            "net10.0",
            true,
            isTool,
            "Library",
            projectReferences ?? []);
    }

    private async Task WriteFileAsync(string relativePath, string content)
    {
        var fullPath = TestPathUtils.PathUnder(_repositoryRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllTextAsync(fullPath, content, Encoding.UTF8);
    }

    private void WriteFile(string relativePath, string content)
    {
        var fullPath = TestPathUtils.PathUnder(_repositoryRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content, Encoding.UTF8);
    }

    private static PackagePayloadInventory CreateReportGeneratorInventory(
        string? versionSourcePath = "Directory.Packages.props",
        string? versionSourceContains = """<PackageVersion Include="ReportGenerator" Version="5.5.10" />""")
    {
        return new PackagePayloadInventory
        {
            Notices =
            {
                new PackagePayloadNoticeRecord
                {
                    Id = "cli-reportgenerator-tool-payload",
                    PackageId = "ForgeTrust.AppSurface.Cli",
                    Component = "ReportGenerator",
                    Version = "5.5.10",
                    License = "Apache-2.0",
                    SourceUrl = "https://github.com/danielpalme/ReportGenerator",
                    PayloadPatterns = { "tools/**/reportgenerator/**" },
                    NoticePaths = { "THIRD-PARTY-NOTICES.md" },
                    Markers = { "ReportGenerator", "5.5.10", "Apache-2.0" },
                    SourcePaths = { "Directory.Packages.props" },
                    VersionSourcePath = versionSourcePath,
                    VersionSourceContains = versionSourceContains
                }
            }
        };
    }

    private static string GetRepositoryRoot(
        [System.Runtime.CompilerServices.CallerFilePath] string sourcePath = "")
    {
        foreach (var startingPath in new[] { sourcePath, Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var current = new DirectoryInfo(startingPath);
            while (current is not null)
            {
                if (File.Exists(CombineSafeChildPath(current.FullName, "ForgeTrust.AppSurface.slnx")) &&
                    Directory.Exists(CombineSafeChildPath(current.FullName, ".github/workflows")))
                {
                    return current.FullName;
                }

                current = current.Parent;
            }
        }

        throw new InvalidOperationException("Could not locate repository root from test base directory.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_repositoryRoot))
        {
            Directory.Delete(_repositoryRoot, recursive: true);
        }
    }

    private sealed class FakeMetadataProvider : IProjectMetadataProvider
    {
        private readonly IReadOnlyDictionary<string, PackageProjectMetadata> _metadataByProject;

        public FakeMetadataProvider(IReadOnlyDictionary<string, PackageProjectMetadata> metadataByProject)
        {
            _metadataByProject = metadataByProject;
        }

        public Task<PackageProjectMetadata> GetMetadataAsync(
            string repositoryRoot,
            string projectPath,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(_metadataByProject[projectPath]);
        }
    }

    private static string ReadOption(IReadOnlyList<string> arguments, string option)
    {
        var index = arguments.ToList().IndexOf(option);
        if (index < 0 || index + 1 >= arguments.Count)
        {
            throw new InvalidOperationException($"Expected option '{option}'.");
        }

        return arguments[index + 1];
    }

    private static (string Output, string Version) ReadPackArguments(CommandRunRequest request)
    {
        var output = ReadOption(request.Arguments, "--output");
        var version = request.Arguments.Single(argument => argument.StartsWith("/p:PackageVersion=", StringComparison.Ordinal))
            .Split('=', 2)[1];
        return (output, version);
    }

    private sealed class RecordingCommandRunner : ICommandRunner
    {
        public List<CommandRunRequest> Requests { get; } = [];

        public IReadOnlyList<string> OperationNames => Requests.Select(request => request.OperationName).ToArray();

        public Task<CommandRunResult> RunAsync(CommandRunRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.OperationName == "dotnet pack")
            {
                var (artifactsDirectory, packageVersion) = ReadPackArguments(request);
                WritePackage(
                    artifactsDirectory,
                    "ForgeTrust.AppSurface.Web",
                    packageVersion,
                    EmptyDependencies);
            }

            return Task.FromResult(new CommandRunResult(string.Empty, string.Empty));
        }
    }

    private sealed class FailedRepositoryRestoreCommandRunner : ICommandRunner
    {
        public List<CommandRunRequest> Requests { get; } = [];

        public Task<CommandRunResult> RunAsync(CommandRunRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var output = request.IncludeStandardOutputOnFailure
                ? "\nFinal stdout:\nrestore stdout diagnostic"
                : string.Empty;
            throw new PackageIndexException($"Failed to restore 'repository' with dotnet restore.{output}");
        }
    }

    private sealed class TailwindPackageRecordingCommandRunner(TailwindProofCase scenario) : ICommandRunner
    {
        public List<CommandRunRequest> Requests { get; } = [];

        public Task<CommandRunResult> RunAsync(CommandRunRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.OperationName == "dotnet pack")
            {
                var (artifactsDirectory, packageVersion) = ReadPackArguments(request);
                var projectPath = request.Arguments[1];
                var packageId = WebPackage;
                if (projectPath.EndsWith(LikeC4Project, StringComparison.Ordinal))
                {
                    packageId = LikeC4Package;
                }
                else if (projectPath.Contains("Web.Tailwind", StringComparison.Ordinal))
                {
                    packageId = "ForgeTrust.AppSurface.Web.Tailwind";
                }
                WritePackage(
                    artifactsDirectory,
                    packageId,
                    packageVersion,
                    EmptyDependencies,
                    rawEntries: string.Equals(packageId, "ForgeTrust.AppSurface.Web.Tailwind", StringComparison.Ordinal)
                        ? TailwindMainPackageEntries()
                        : null);
            }

            if (scenario == TailwindProofCase.LikeC4Failed && request.OperationName == "LikeC4 packed consumer proof")
            {
                return Task.FromException<CommandRunResult>(new PackageIndexException("simulated later LikeC4 proof failure"));
            }

            if (request.OperationName == "Tailwind packed consumer proof")
            {
                if (scenario == TailwindProofCase.CancelledDuringTailwind)
                {
                    return Task.FromCanceled<CommandRunResult>(new CancellationToken(canceled: true));
                }

                if (IsTailwindProofFailure(scenario))
                {
                    return Task.FromException<CommandRunResult>(new PackageIndexException("simulated tailwind proof stderr"));
                }

                var workDirectory = ReadOption(request.Arguments, "--work-directory");
                var assetsPath = TestPathUtils.PathUnder(workDirectory, "consumer", "obj", "project.assets.json");
                Directory.CreateDirectory(Path.GetDirectoryName(assetsPath)!);
                var version = ReadOption(request.Arguments, "--package-version");
                File.WriteAllText(assetsPath, CreateTailwindConsumerAssets(version, scenario == TailwindProofCase.InvalidClosure));
            }

            return Task.FromResult(new CommandRunResult(string.Empty, string.Empty));
        }

        private static string CreateTailwindConsumerAssets(string packageVersion, bool invalid)
        {
            var target = new Dictionary<string, object>();
            var libraries = new Dictionary<string, object>();
            if (!invalid)
            {
                foreach (var packageId in new[] { "ForgeTrust.AppSurface.Web", "ForgeTrust.AppSurface.Web.Tailwind" })
                {
                    var key = $"{packageId}/{packageVersion}";
                    target[key] = new { type = "package", dependencies = new Dictionary<string, string>() };
                    libraries[key] = new { type = "package", path = $"{packageId.ToLowerInvariant()}/{packageVersion}", sha512 = "fixture-content-hash" };
                }
            }

            var assets = JsonSerializer.Serialize(new
            {
                targets = new Dictionary<string, object> { ["net10.0"] = target },
                libraries,
                project = new { frameworks = new { net10_0 = new { } }, restore = new { } }
            });
            return assets.Replace("net10_0", "net10.0", StringComparison.Ordinal);
        }
    }

    private sealed class RecordingExternalCommandRunner : IExternalCommandRunner
    {
        private readonly Queue<object> _results;

        public RecordingExternalCommandRunner(IEnumerable<object> results)
        {
            _results = new Queue<object>(results);
        }

        public List<ExternalCommandRequest> Requests { get; } = [];

        public Task<ExternalCommandResult> RunAsync(
            ExternalCommandRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (_results.Count == 0)
            {
                return Task.FromResult(new ExternalCommandResult(0, string.Empty, string.Empty));
            }

            var result = _results.Dequeue();
            if (result is Exception exception)
            {
                throw exception;
            }

            return Task.FromResult((ExternalCommandResult)result);
        }
    }

    private static CoverageCliConsumerProofSemanticProof CreatePassedSemanticProof()
        => new(
            null,
            new CoverageCliConsumerProofSemanticOutcome("passed", null, null, [], null),
            new CoverageCliConsumerProofSemanticOutcome("passed", null, null, [], null),
            []);

    private sealed class RecordingCoverageCliConsumerProofWorkflow : ICoverageCliConsumerProofWorkflow
    {
        private readonly bool _succeeded;
        private readonly Action<PackageArtifactValidationReport>? _onRun;

        public RecordingCoverageCliConsumerProofWorkflow(
            bool succeeded,
            Action<PackageArtifactValidationReport>? onRun = null)
        {
            _succeeded = succeeded;
            _onRun = onRun;
        }

        public List<CoverageCliConsumerProofRequest> Requests { get; } = [];

        public Task<CoverageCliConsumerProofReport> RunAsync(
            CoverageCliConsumerProofRequest request,
            PackageArtifactValidationReport validationReport,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            _onRun?.Invoke(validationReport);
            var selectedArtifact = validationReport.Entries
                .Select(entry => new CoverageCliConsumerProofSelectedArtifact(
                    entry.PackageId,
                    entry.ProjectPath,
                    entry.ArtifactPath,
                    entry.ToolCommandName,
                    "test-sha512"))
                .FirstOrDefault();
            return Task.FromResult(new CoverageCliConsumerProofReport(
                request.PackageVersion,
                request.WorkDirectory,
                request.Source,
                selectedArtifact,
                CombineSafeChildPath(request.WorkDirectory, "NuGet.tool.config"),
                CombineSafeChildPath(request.WorkDirectory, "NuGet.fixture.config"),
                CombineSafeChildPath(request.WorkDirectory, "logs"),
                [],
                [],
                _succeeded ? string.Empty : "proof failed",
                "dotnet run -- verify-packages",
                _succeeded ? CreatePassedSemanticProof() : CoverageCliConsumerProofSemanticProof.NotRun));
        }

    }

    private sealed class RecordingDocsPackageConsumerProofWorkflow : IDocsPackageConsumerProofWorkflow
    {
        private readonly bool _succeeded;

        public RecordingDocsPackageConsumerProofWorkflow(bool succeeded)
        {
            _succeeded = succeeded;
        }

        public List<DocsPackageConsumerProofRequest> Requests { get; } = [];

        public Task<DocsPackageConsumerProofReport> RunAsync(
            DocsPackageConsumerProofRequest request,
            PackageArtifactValidationReport validationReport,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var selectedArtifact = validationReport.Entries
                .Where(entry => string.Equals(entry.PackageId, DocsPackageConsumerProofWorkflow.DocsPackageId, StringComparison.OrdinalIgnoreCase))
                .Select(entry => new DocsPackageConsumerProofSelectedArtifact(
                    entry.PackageId,
                    entry.ProjectPath,
                    entry.ArtifactPath,
                    "test-sha512"))
                .FirstOrDefault();
            return Task.FromResult(new DocsPackageConsumerProofReport(
                request.PackageVersion,
                request.WorkDirectory,
                request.Source,
                selectedArtifact,
                CombineSafeChildPath(request.WorkDirectory, "NuGet.config"),
                CombineSafeChildPath(request.WorkDirectory, "consumer.csproj"),
                CombineSafeChildPath(request.WorkDirectory, "packages.lock.json"),
                CombineSafeChildPath(request.WorkDirectory, "obj/project.assets.json"),
                [],
                CombineSafeChildPath(request.WorkDirectory, "logs"),
                [],
                _succeeded
                    ? new DocsPackageConsumerGraphVerification(
                        CombineSafeChildPath(request.WorkDirectory, "obj/project.assets.json"),
                        CombineSafeChildPath(request.WorkDirectory, "packages.lock.json"),
                        [])
                    : null,
                _succeeded ? string.Empty : "proof failed",
                "dotnet run -- verify-packages"));
        }
    }

    private sealed class DocsProofRecordingCommandRunner : IExternalCommandRunner
    {
        private readonly string _packageVersion;
        private readonly bool _corruptAssetsBeforeLockedRestore;
        private readonly string? _failingOperationName;

        public DocsProofRecordingCommandRunner(
            string packageVersion,
            string? failingOperationName = null,
            bool corruptAssetsBeforeLockedRestore = false)
        {
            _packageVersion = packageVersion;
            _failingOperationName = failingOperationName;
            _corruptAssetsBeforeLockedRestore = corruptAssetsBeforeLockedRestore;
        }

        public List<ExternalCommandRequest> Requests { get; } = [];

        public bool LockedRestoreObservedGeneratedGraph { get; private set; }

        public async Task<ExternalCommandResult> RunAsync(
            ExternalCommandRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (string.Equals(request.OperationName, _failingOperationName, StringComparison.Ordinal))
            {
                return new ExternalCommandResult(1, string.Empty, "restore failed");
            }

            if (request.OperationName == "dotnet restore consumer")
            {
                var projectPath = request.Arguments[1];
                var consumerDirectory = Path.GetDirectoryName(projectPath)!;
                var assetsDirectory = CombineSafeChildPath(consumerDirectory, "obj");
                Directory.CreateDirectory(assetsDirectory);
                await File.WriteAllTextAsync(
                    CombineSafeChildPath(consumerDirectory, "packages.lock.json"),
                    $$"""
                    {
                      "version": 2,
                      "dependencies": {
                        "net10.0": {
                          "ForgeTrust.AppSurface.Docs": {
                            "type": "Direct",
                            "resolved": "{{_packageVersion}}",
                            "dependencies": {
                              "AngleSharp": "[1.11.3]",
                              "AngleSharp.Css": "[1.6.1]",
                              "HtmlSanitizer": "[11.0.103]"
                            }
                          }
                        }
                      }
                    }
                    """,
                    cancellationToken);
                await File.WriteAllTextAsync(
                    CombineSafeChildPath(assetsDirectory, "project.assets.json"),
                    $$"""
                    {
                      "libraries": {
                        "ForgeTrust.AppSurface.Docs/{{_packageVersion}}": { "type": "package" },
                        "AngleSharp/1.11.3": { "type": "package" },
                        "AngleSharp.Css/1.6.1": { "type": "package" },
                        "HtmlSanitizer/11.0.103": { "type": "package" }
                      },
                      "targets": {
                        "net10.0": {
                          "ForgeTrust.AppSurface.Docs/{{_packageVersion}}": {
                            "type": "package",
                            "dependencies": {
                              "AngleSharp": "[1.11.3]",
                              "AngleSharp.Css": "[1.6.1]",
                              "HtmlSanitizer": "[11.0.103]"
                            }
                          }
                        }
                      }
                    }
                    """,
                    cancellationToken);
            }
            else if (request.OperationName == "dotnet restore consumer --locked-mode")
            {
                var projectPath = request.Arguments[1];
                var consumerDirectory = Path.GetDirectoryName(projectPath)!;
                var lockPath = CombineSafeChildPath(consumerDirectory, "packages.lock.json");
                var assetsPath = CombineSafeChildPath(consumerDirectory, "obj/project.assets.json");
                if (_corruptAssetsBeforeLockedRestore)
                {
                    await File.WriteAllTextAsync(assetsPath, "{}", cancellationToken);
                }

                LockedRestoreObservedGeneratedGraph = File.Exists(lockPath)
                    && File.Exists(assetsPath)
                    && File.ReadAllText(lockPath).Contains("[1.11.3]", StringComparison.Ordinal)
                    && File.ReadAllText(assetsPath).Contains("[11.0.103]", StringComparison.Ordinal);
            }

            return new ExternalCommandResult(0, string.Empty, string.Empty);
        }
    }

    private sealed class CoverageProofRecordingCommandRunner : IExternalCommandRunner
    {
        private readonly string _packageVersion;
        private readonly bool _createFailingGateReports;
        private readonly bool _createCoverageRunArtifacts;
        private readonly bool _createCoverageMsbuildRunArtifacts;
        private readonly bool _createCoverageMergeArtifacts;
        private readonly bool _createPassingGateReports;
        private readonly string? _failOperationName;
        private readonly string? _failTimeoutDescriptionContains;
        private readonly string _executionHelpOutput;
        private readonly string _consumerRunOutput;
        private readonly bool _intentionallyFailingGateExitsNonZero;
        private readonly bool _emitCoverageRunExclusionEvidence;
        private readonly bool _createExcludedProjectArtifacts;
        private readonly string _canaryHelpOutput;
        private readonly string _canaryPassOutput;
        private readonly string _canaryPassError;
        private readonly string _canaryNonPassOutput;
        private readonly string _canaryNonPassError;
        private readonly string? _patchTargetJson;
        private readonly string? _patchTargetMarkdown;
        private readonly string? _stalePatchTargetDirectoryName;
        private readonly bool _sendCanaryRequests;
        private readonly string _reportedPackageVersion;
        private readonly string _releasePreviewOutput;
        private readonly string _releaseApplyOutput;
        private readonly string _releaseOutputContents;
        private readonly bool _createReleaseOutput;
        private readonly bool _createInvalidRawCoverage;
        private readonly bool _createMergedCoverageLoss;
        private readonly bool _createMissingSelectedRawCoverage;
        private readonly bool _createShardDirectoryFile;

        public CoverageProofRecordingCommandRunner(
            string packageVersion,
            bool createFailingGateReports,
            bool createCoverageRunArtifacts = true,
            bool createCoverageMsbuildRunArtifacts = true,
            bool createCoverageMergeArtifacts = true,
            bool createPassingGateReports = true,
            string? failOperationName = null,
            string? failTimeoutDescriptionContains = null,
            bool intentionallyFailingGateExitsNonZero = true,
            bool emitCoverageRunExclusionEvidence = true,
            bool createExcludedProjectArtifacts = false,
            string? canaryHelpOutput = null,
            string? canaryPassOutput = null,
            string? canaryPassError = null,
            string? canaryNonPassOutput = null,
            string? canaryNonPassError = null,
            string? patchTargetJson = null,
            string? patchTargetMarkdown = null,
            string? stalePatchTargetDirectoryName = null,
            bool sendCanaryRequests = true,
            string? reportedPackageVersion = null,
            string? releasePreviewOutput = null,
            string? releaseApplyOutput = null,
            string? releaseOutputContents = null,
            bool createInvalidRawCoverage = false,
            bool createMergedCoverageLoss = false,
            bool createMissingSelectedRawCoverage = false,
            bool createShardDirectoryFile = false,
            bool createReleaseOutput = true,
            string? executionHelpOutput = null,
            string? consumerRunOutput = null)
        {
            _packageVersion = packageVersion;
            _createFailingGateReports = createFailingGateReports;
            _createCoverageRunArtifacts = createCoverageRunArtifacts;
            _createCoverageMsbuildRunArtifacts = createCoverageMsbuildRunArtifacts;
            _createCoverageMergeArtifacts = createCoverageMergeArtifacts;
            _createPassingGateReports = createPassingGateReports;
            _failOperationName = failOperationName;
            _failTimeoutDescriptionContains = failTimeoutDescriptionContains;
            _executionHelpOutput = executionHelpOutput ?? "USAGE --bundle-dir <directory> --execution <resource> --poll-interval <duration>";
            _consumerRunOutput = consumerRunOutput ?? "GcpCloudRunExecutionObserver:ConsumerReader";
            _intentionallyFailingGateExitsNonZero = intentionallyFailingGateExitsNonZero;
            _emitCoverageRunExclusionEvidence = emitCoverageRunExclusionEvidence;
            _createExcludedProjectArtifacts = createExcludedProjectArtifacts;
            _canaryHelpOutput = canaryHelpOutput ?? "USAGE\nappsurface canary poll --marker-env <variable> --bearer-token-env <variable>";
            _canaryPassOutput = canaryPassOutput ?? "{\"outcome\":\"pass\"}";
            _canaryPassError = canaryPassError ?? string.Empty;
            _canaryNonPassOutput = canaryNonPassOutput ?? "{\"outcome\":\"stale\"}";
            _canaryNonPassError = canaryNonPassError ?? string.Empty;
            _patchTargetJson = patchTargetJson;
            _patchTargetMarkdown = patchTargetMarkdown;
            _stalePatchTargetDirectoryName = stalePatchTargetDirectoryName;
            _sendCanaryRequests = sendCanaryRequests;
            _reportedPackageVersion = reportedPackageVersion ?? packageVersion;
            _releasePreviewOutput = releasePreviewOutput ?? "Preview only. Would write releases/v1.4.0.md; re-run with --apply to make that change.";
            _releaseApplyOutput = releaseApplyOutput ?? "Wrote composed release note to releases/v1.4.0.md.";
            _releaseOutputContents = releaseOutputContents ?? "# Composed consumer release note\n\n- The packaged tool composes consumer release notes.\n";
            _createReleaseOutput = createReleaseOutput;
            _createInvalidRawCoverage = createInvalidRawCoverage;
            _createMergedCoverageLoss = createMergedCoverageLoss;
            _createMissingSelectedRawCoverage = createMissingSelectedRawCoverage;
            _createShardDirectoryFile = createShardDirectoryFile;
        }

        public List<ExternalCommandRequest> Requests { get; } = [];

        public Task<ExternalCommandResult> RunAsync(
            ExternalCommandRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (string.Equals(request.OperationName, _failOperationName, StringComparison.Ordinal)
                && (_failTimeoutDescriptionContains is null
                    || request.TimeoutDescription.Contains(_failTimeoutDescriptionContains, StringComparison.Ordinal)))
            {
                return Task.FromResult(new ExternalCommandResult(2, string.Empty, $"{request.OperationName} failed"));
            }

            if (request.OperationName == "appsurface --version")
            {
                return Task.FromResult(new ExternalCommandResult(0, _reportedPackageVersion, string.Empty));
            }

            if (request.OperationName == "appsurface deployment gcp-cloud-run observe-execution --help")
            {
                return Task.FromResult(new ExternalCommandResult(0, _executionHelpOutput, string.Empty));
            }

            if (request.OperationName == "dotnet run Cloud Run API consumer")
            {
                return Task.FromResult(new ExternalCommandResult(0, _consumerRunOutput, string.Empty));
            }

            if (request.OperationName == "appsurface release compose preview")
            {
                return Task.FromResult(new ExternalCommandResult(0, _releasePreviewOutput, string.Empty));
            }

            if (request.OperationName == "appsurface release compose apply")
            {
                var rootDirectory = ReadOption(request.Arguments, "--root");
                var outputPath = ReadOption(request.Arguments, "--output");
                var path = TestPathUtils.PathUnder(rootDirectory, outputPath);
                if (_createReleaseOutput)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, _releaseOutputContents);
                }

                return Task.FromResult(new ExternalCommandResult(0, _releaseApplyOutput, string.Empty));
            }

            if (request.OperationName == "appsurface canary poll --help")
            {
                return Task.FromResult(new ExternalCommandResult(
                    0,
                    _canaryHelpOutput,
                    string.Empty));
            }

            if (request.OperationName == "appsurface canary poll pass")
            {
                return RunCanaryPollAsync(request, 0, _canaryPassOutput, _canaryPassError, _sendCanaryRequests, cancellationToken);
            }

            if (request.OperationName == "appsurface canary poll non-pass")
            {
                return RunCanaryPollAsync(request, 3, _canaryNonPassOutput, _canaryNonPassError, _sendCanaryRequests, cancellationToken);
            }

            if (request.OperationName == "appsurface coverage run")
            {
                var outputDirectory = ReadOption(request.Arguments, "--output");
                if (_createCoverageRunArtifacts)
                {
                    CreateCoverageRunArtifacts(
                        outputDirectory,
                        _createExcludedProjectArtifacts,
                        cobertura: _createInvalidRawCoverage
                            ? SmokeCobertura.Replace("number=\"7\" hits=\"2\"", "number=\"7\" hits=\"0\"", StringComparison.Ordinal)
                            : SmokeCobertura,
                        createProjectCoverageReport: !_createMissingSelectedRawCoverage);
                }

                if (_createShardDirectoryFile)
                {
                    File.WriteAllText(
                        CombineSafeChildPath(Path.GetDirectoryName(outputDirectory)!, "coverage-shards"),
                        "not a directory",
                        Encoding.UTF8);
                }

                return Task.FromResult(new ExternalCommandResult(
                    0,
                    _emitCoverageRunExclusionEvidence
                        ? """
                          coverage run passed
                            skip Smoke.Browser.Tests/Smoke.Browser.Tests.csproj: matched --exclude-test-project pattern(s): '**/Smoke.Browser.Tests.csproj'
                          """
                        : "coverage run passed",
                    string.Empty));
            }

            if (request.OperationName == "appsurface coverage run msbuild")
            {
                var outputDirectory = ReadOption(request.Arguments, "--output");
                if (_createCoverageMsbuildRunArtifacts)
                {
                    CreateCoverageRunArtifacts(outputDirectory, createExcludedProjectArtifacts: false, projectName: "Smoke.Msbuild.Tests");
                }

                return Task.FromResult(new ExternalCommandResult(0, "coverage run msbuild passed", string.Empty));
            }

            if (request.OperationName == "appsurface coverage merge")
            {
                var outputDirectory = ReadOption(request.Arguments, "--output");
                if (_createCoverageMergeArtifacts)
                {
                    CreateCoverageMergeArtifacts(
                        outputDirectory,
                        _createMergedCoverageLoss
                            ? SmokeCobertura.Replace("number=\"7\" hits=\"2\"", "number=\"7\" hits=\"0\"", StringComparison.Ordinal)
                            : SmokeCobertura);
                }

                return Task.FromResult(new ExternalCommandResult(0, "coverage merge passed", string.Empty));
            }

            if (request.OperationName is "appsurface coverage gate" or "appsurface coverage gate patch targets" or "appsurface coverage gate patch-target cleanup")
            {
                var outputDirectory = ReadOption(request.Arguments, "--output");
                var isFailingGate = request.TimeoutDescription.Contains("intentionally failing", StringComparison.Ordinal);
                if ((isFailingGate && _createFailingGateReports)
                    || (!isFailingGate && _createPassingGateReports))
                {
                    CreateCoverageGateArtifacts(
                        outputDirectory,
                        request.Arguments.Contains("--diff-file", StringComparer.Ordinal),
                        _patchTargetJson,
                        _patchTargetMarkdown,
                        _stalePatchTargetDirectoryName);
                }

                return Task.FromResult(isFailingGate
                    ? new ExternalCommandResult(
                        _intentionallyFailingGateExitsNonZero ? 1 : 0,
                        "ASCOV020 Coverage gate failed.",
                        string.Empty)
                    : new ExternalCommandResult(0, "Coverage gate passed.", string.Empty));
            }

            return Task.FromResult(new ExternalCommandResult(0, $"{request.OperationName} passed", string.Empty));
        }

        private static async Task<ExternalCommandResult> RunCanaryPollAsync(
            ExternalCommandRequest request,
            int exitCode,
            string standardOutput,
            string standardError,
            bool sendCanaryRequest,
            CancellationToken cancellationToken)
        {
            if (sendCanaryRequest)
            {
                var environment = request.Environment ?? throw new InvalidOperationException("Expected canary proof environment.");
                var markerEnvironmentVariable = ReadOption(request.Arguments, "--marker-env");
                var tokenEnvironmentVariable = ReadOption(request.Arguments, "--bearer-token-env");
                if (!environment.TryGetValue(markerEnvironmentVariable, out var marker)
                    || !environment.TryGetValue(tokenEnvironmentVariable, out var token))
                {
                    throw new InvalidOperationException("Expected canary proof credentials.");
                }

                using var client = new HttpClient();
                using var canaryRequest = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{ReadOption(request.Arguments, "--url")}/_appsurface/canaries/package.consumer-proof");
                canaryRequest.Headers.Add("Authorization", $"Bearer {token}");
                canaryRequest.Headers.Add("X-AppSurface-Canary-Marker", marker);
                using var response = await client.SendAsync(canaryRequest, cancellationToken);
                response.EnsureSuccessStatusCode();
            }

            return new ExternalCommandResult(exitCode, standardOutput, standardError);
        }

        private static void CreateCoverageRunArtifacts(
            string outputDirectory,
            bool createExcludedProjectArtifacts,
            string projectName = "Smoke.Tests",
            string? cobertura = null,
            bool createProjectCoverageReport = true)
        {
            var projectDirectory = CombineSafeChildPath(outputDirectory, $"projects/{projectName}-123");
            Directory.CreateDirectory(projectDirectory);
            if (createExcludedProjectArtifacts)
            {
                Directory.CreateDirectory(CombineSafeChildPath(outputDirectory, "projects/Smoke.Browser.Tests-456"));
            }
            var coverage = cobertura ?? SmokeCobertura;
            File.WriteAllText(CombineSafeChildPath(outputDirectory, "coverage.cobertura.xml"), coverage, Encoding.UTF8);
            File.WriteAllText(CombineSafeChildPath(outputDirectory, "summary.txt"), "summary", Encoding.UTF8);
            File.WriteAllText(CombineSafeChildPath(outputDirectory, "timings.json"), "{}", Encoding.UTF8);
            File.WriteAllText(CombineSafeChildPath(outputDirectory, ".appsurface-coverage-output"), "owned", Encoding.UTF8);
            File.WriteAllText(CombineSafeChildPath(projectDirectory, "dotnet-test.log"), "tests", Encoding.UTF8);
            File.WriteAllText(
                CombineSafeChildPath(projectDirectory, "coverage-project.json"),
                $$"""
                {
                  "schemaVersion": 1,
                  "projectPath": "{{projectName}}/{{projectName}}.csproj",
                  "slug": "{{projectName}}-123"
                }
                """,
                Encoding.UTF8);
            if (createProjectCoverageReport)
            {
                File.WriteAllText(CombineSafeChildPath(projectDirectory, "coverage.cobertura.xml"), coverage, Encoding.UTF8);
            }
        }

        private static void CreateCoverageMergeArtifacts(string outputDirectory, string? cobertura = null)
        {
            var inputDirectory = CombineSafeChildPath(outputDirectory, "reportgenerator-input/000001-Smoke.Tests");
            Directory.CreateDirectory(inputDirectory);
            var coverage = cobertura ?? SmokeCobertura;
            File.WriteAllText(CombineSafeChildPath(outputDirectory, "coverage.cobertura.xml"), coverage, Encoding.UTF8);
            File.WriteAllText(CombineSafeChildPath(outputDirectory, "summary.txt"), "summary", Encoding.UTF8);
            File.WriteAllText(CombineSafeChildPath(outputDirectory, "timings.json"), "{}", Encoding.UTF8);
            File.WriteAllText(CombineSafeChildPath(inputDirectory, "coverage.cobertura.xml"), coverage, Encoding.UTF8);
        }

        private const string SmokeCobertura = """
            <coverage line-rate="1" branch-rate="1" lines-covered="2" lines-valid="2" branches-covered="2" branches-valid="2" version="1" timestamp="0">
              <sources><source>.</source></sources>
              <packages>
                <package name="Smoke" line-rate="1" branch-rate="1" complexity="1">
                  <classes>
                    <class name="Smoke.Calculator" filename="Smoke/Calculator.cs" line-rate="1" branch-rate="1" complexity="1">
                      <methods>
                        <method name="Sign" signature="(System.Int32)" line-rate="1" branch-rate="1" complexity="1">
                          <lines>
                            <line number="7" hits="2" branch="True" condition-coverage="100% (2/2)">
                              <conditions><condition number="0" type="jump" coverage="100%" /></conditions>
                            </line>
                          </lines>
                        </method>
                      </methods>
                      <lines>
                        <line number="5" hits="2" />
                        <line number="7" hits="2" branch="True" condition-coverage="100% (2/2)">
                          <conditions><condition number="0" type="jump" coverage="100%" /></conditions>
                        </line>
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """;

        private static void CreateCoverageGateArtifacts(
            string outputDirectory,
            bool includesPatchTargets,
            string? patchTargetJson,
            string? patchTargetMarkdown,
            string? stalePatchTargetDirectoryName)
        {
            Directory.CreateDirectory(outputDirectory);
            File.WriteAllText(CombineSafeChildPath(outputDirectory, "coverage-gate.json"), "{}", Encoding.UTF8);
            File.WriteAllText(CombineSafeChildPath(outputDirectory, "coverage-gate.md"), "# Gate", Encoding.UTF8);
            var patchTargetsJson = CombineSafeChildPath(outputDirectory, "coverage-patch-targets.json");
            var patchTargetsMarkdown = CombineSafeChildPath(outputDirectory, "coverage-patch-targets.md");
            if (includesPatchTargets)
            {
                File.WriteAllText(
                    patchTargetsJson,
                    patchTargetJson ?? "{\"schemaVersion\":1,\"targets\":[{\"path\":\"Smoke/Calculator.cs\",\"line\":9,\"reasons\":[\"uncovered-line\"],\"lineCovered\":false,\"conditions\":null,\"gateDimensions\":[\"patchLine\"]}]}",
                    Encoding.UTF8);
                File.WriteAllText(
                    patchTargetsMarkdown,
                    patchTargetMarkdown
                    ?? """
                       # Patch Coverage Targets

                       ## `Smoke/Calculator.cs`

                       | Line | Reasons | Line covered | Conditions | Gate dimensions |
                       | ---: | --- | --- | --- | --- |
                       | 9 | uncovered-line | no | — | patchLine |
                       """,
                    Encoding.UTF8);
                return;
            }

            DeleteOrLeavePatchTargetDirectory(patchTargetsJson, stalePatchTargetDirectoryName);
            DeleteOrLeavePatchTargetDirectory(patchTargetsMarkdown, stalePatchTargetDirectoryName);
        }

        private static void DeleteOrLeavePatchTargetDirectory(string path, string? stalePatchTargetDirectoryName)
        {
            if (string.Equals(Path.GetFileName(path), stalePatchTargetDirectoryName, StringComparison.Ordinal))
            {
                File.Delete(path);
                Directory.CreateDirectory(path);
                return;
            }

            File.Delete(path);
        }
    }
}
