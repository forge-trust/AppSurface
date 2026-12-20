using System.Text.Json;
using System.Text.Json.Serialization;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class DocsProjectHandoffReaderTests : IDisposable
{
    private static readonly JsonSerializerOptions HandoffJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("appsurface-handoff-reader-test-");

    private const string Origin = "http://127.0.0.1:5017";

    private string HandoffPath => TestPathUtils.PathUnder(_root.FullName, "handoff.json");

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    [InlineData("http://0.0.0.0:5001")]
    [InlineData("https://192.0.2.1:5001")]
    [InlineData("http://localhost:0")]
    [InlineData("ftp://127.0.0.1")]
    [InlineData("http://user@localhost")]
    [InlineData("https://[::1]/path")]
    [InlineData("http://localhost?query")]
    [InlineData("http://localhost#fragment")]
    public async Task RejectsMissingOrUnsafeListenerOrigins(string? origin)
    {
        var document = CreateExport() with { Origin = origin };
        await File.WriteAllTextAsync(HandoffPath, JsonSerializer.Serialize(document, HandoffJson));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync());

        Assert.Contains("bound HTTP or HTTPS loopback", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcceptsTheConsumingHostsConfiguredPreviewRoot()
    {
        await WriteAsync(AppSurfaceDocsProjectHandoffDocument.CreatePreview("run", "architecture", "/architecture/guide"));

        var handoff = await ReadAsync("preview", "Architecture");

        Assert.Equal("/architecture/guide", handoff.DocsRootPath);
        Assert.Null(handoff.Export);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsTheSelectedInstancesPreviewRejection(bool strict)
    {
        await WriteAsync(AppSurfaceDocsProjectHandoffDocument.CreatePreview(
            "run", "architecture", "/architecture/guide", "The selected Docs snapshot fails strict preview."));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync("preview", "architecture", strict));

        Assert.Equal("The selected Docs snapshot fails strict preview.", error.Message);
    }

    [Fact]
    public async Task AcceptsTheExactExportProjectionAndAssetInventory()
    {
        var expected = CreateExport();
        await WriteAsync(expected);

        var handoff = await ReadAsync();

        Assert.Equal("/docs", handoff.DocsRootPath);
        var export = Assert.IsType<AppSurfaceDocsProjectExportData>(handoff.Export);
        Assert.Equal(4096, export.MaxRewrittenFileSizeBytes);
        Assert.Equal(expected.Assets, export.Assets);
        Assert.Collection(
            export.RouteManifest.Entries,
            root => Assert.Equal(string.Empty, root.CanonicalRoutePath),
            guide => Assert.Equal("/docs/guide", guide.CanonicalRoutePath));
        Assert.Equal(
            new AppSurfaceDocsConceptExportPage("/docs/guide", "en", "guide", "Guide", false, false),
            Assert.Single(export.ConceptPages));
    }

    [Theory]
    [InlineData("text/javascript")]
    [InlineData("application/javascript")]
    [InlineData("text/ecmascript")]
    [InlineData("application/ecmascript")]
    [InlineData("Text/JavaScript; charset=utf-8")]
    public async Task AcceptsJavaScriptMediaTypesWithoutChangingTheV1Inventory(string contentType)
    {
        var document = CreateExport(contentType: contentType);
        await WriteAsync(document);

        var handoff = await ReadAsync();

        var export = Assert.IsType<AppSurfaceDocsProjectExportData>(handoff.Export);
        Assert.Equal(contentType, Assert.Single(export.Assets).ContentType);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("text/html")]
    [InlineData("application/octet-stream")]
    [InlineData("text/javascript, text/html")]
    [InlineData("text/javascript; charset=\"unterminated")]
    public async Task RejectsInvalidModuleMediaTypesEvenWithMatchingV1Digests(string? contentType)
    {
        await WriteAsync(CreateExport(contentType: contentType));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync());

        Assert.Contains("invalid JavaScript media type", failure.Message, StringComparison.Ordinal);
        Assert.Contains("/docs/_fence-assets/likec4/viewer.js", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("mode")]
    [InlineData("run")]
    [InlineData("instance")]
    [InlineData("absolute root")]
    [InlineData("dotdot root")]
    [InlineData("query root")]
    [InlineData("fragment root")]
    [InlineData("backslash root")]
    [InlineData("relative root")]
    [InlineData("long root")]
    public async Task RejectsAReceiptFromAnUnrelatedProcessOrRoot(string scenario)
    {
        var document = AppSurfaceDocsProjectHandoffDocument.CreatePreview("run", "default", "/docs");
        document = scenario switch
        {
            "version" => document with { SchemaVersion = 2 },
            "mode" => document with { Mode = "export" },
            "run" => document with { RunId = "other-run" },
            "instance" => document with { InstanceName = "another-instance" },
            "absolute root" => document with { DocsRootPath = "//example.test/docs" },
            "dotdot root" => document with { DocsRootPath = "/docs/../other" },
            "query root" => document with { DocsRootPath = "/docs?preview=1" },
            "fragment root" => document with { DocsRootPath = "/docs#preview" },
            "backslash root" => document with { DocsRootPath = "/docs\\guide" },
            "relative root" => document with { DocsRootPath = "docs" },
            "long root" => document with { DocsRootPath = "/" + new string('a', 2048) },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        await WriteAsync(document);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync("preview"));

        Assert.Contains("run identity", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("oversized")]
    [InlineData("malformed")]
    public async Task RejectsBrokenHandoffFiles(string scenario)
    {
        var body = scenario switch
        {
            "empty" => string.Empty,
            "oversized" => new string(' ', AppSurfaceDocsProjectHandoffService.MaxHandoffBytes + 1),
            "malformed" => "{",
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        await File.WriteAllTextAsync(HandoffPath, body);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync());
    }

    [Fact]
    public async Task ReportsTheChildsDenialBeforeRequiringSnapshotFields()
    {
        await WriteAsync(AppSurfaceDocsProjectHandoffDocument.CreateExportFailure(
            "run", "default", "/docs", "/docs", "The consuming host denied anonymous access."));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync());

        Assert.Contains("denied anonymous access", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsD9DenialWhenTheHostDoesNotGiveAReason()
    {
        await WriteAsync(CreateExport() with { ExportEligible = false, Rejection = null });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync());

        Assert.Contains("not eligible for anonymous static export", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unrecognized")]
    [InlineData("99")]
    public async Task RejectsUnknownRouteAliasKinds(string kind)
    {
        var document = CreateExport();
        var guide = document.Routes![1];
        var aliases = new AppSurfaceDocsProjectHandoffAlias[] { new("/docs/old-guide", "/docs/old-guide", kind) };
        await WriteAsync(document with { Routes = [document.Routes[0], guide with { RecoveryAliases = aliases }] });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync());

        Assert.Contains("unknown route-alias kind", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsCanonicalRouteCollisionsBeforeCrawling()
    {
        var document = CreateExport();
        var guide = document.Routes![1];
        await WriteAsync(document with { Routes = [document.Routes[0], guide, guide with { SourcePath = "duplicate.md" }] });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync());

        Assert.Contains("unsafe or ambiguous route manifest", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing routes")]
    [InlineData("missing concepts")]
    [InlineData("missing diagnostics")]
    [InlineData("missing assets")]
    [InlineData("missing route root")]
    [InlineData("unsafe route root")]
    [InlineData("oversized viewer inventory")]
    [InlineData("invalid viewer provider")]
    [InlineData("long viewer identifier")]
    [InlineData("bad rewrite limit")]
    [InlineData("bad snapshot digest")]
    [InlineData("bad generation digest")]
    [InlineData("tampered snapshot digest")]
    [InlineData("tampered generation digest")]
    [InlineData("duplicate viewer")]
    [InlineData("viewer length")]
    [InlineData("viewer exceeds byte limit")]
    [InlineData("viewer path")]
    [InlineData("viewer hash")]
    [InlineData("null route record")]
    [InlineData("null concept record")]
    [InlineData("null diagnostic record")]
    [InlineData("null asset record")]
    [InlineData("null recovery alias")]
    [InlineData("null declared alias")]
    public async Task RejectsIncompleteSnapshotMetadataAndInvalidAssets(string scenario)
    {
        var document = CreateExport();
        var asset = Assert.Single(document.Assets!);
        document = scenario switch
        {
            "missing routes" => document with { Routes = null },
            "missing concepts" => document with { Concepts = null },
            "missing diagnostics" => document with { Diagnostics = null },
            "missing assets" => document with { Assets = null },
            "missing route root" => document with { RouteRootPath = null },
            "unsafe route root" => document with { RouteRootPath = "//other.test/docs" },
            "oversized viewer inventory" => document with { Assets = Enumerable.Repeat(asset, 4097).ToArray() },
            "invalid viewer provider" => document with { Assets = [asset with { ProviderId = "likec4%2Fother" }] },
            "long viewer identifier" => document with { Assets = [asset with { AssetId = new string('a', 129) }] },
            "bad rewrite limit" => document with { MaxRewrittenFileSizeBytes = 0 },
            "bad snapshot digest" => document with { SnapshotId = "invalid" },
            "bad generation digest" => document with { AssetGenerationId = "invalid" },
            "tampered snapshot digest" => document with { SnapshotId = new string('a', 64) },
            "tampered generation digest" => document with { AssetGenerationId = new string('a', 64) },
            "duplicate viewer" => RecomputeDigests(document with { Assets = [asset, asset] }),
            "viewer length" => document with { Assets = [asset with { Length = -1 }] },
            "viewer exceeds byte limit" => RecomputeDigests(document with
            {
                Assets = [asset with { Length = 32 * 1024 * 1024 + 1 }]
            }),
            "viewer path" => document with { Assets = [asset with { RoutePath = "//example.test/viewer.js" }] },
            "viewer hash" => document with { Assets = [asset with { Sha256 = "invalid" }] },
            "null route record" => document with { Routes = [null!] },
            "null concept record" => document with { Concepts = [null!] },
            "null diagnostic record" => document with { Diagnostics = [null!] },
            "null asset record" => document with { Assets = [null!] },
            "null recovery alias" => document with
            {
                Routes = [document.Routes![0] with { RecoveryAliases = [null!] }]
            },
            "null declared alias" => document with
            {
                Routes = [document.Routes![0] with { DeclaredAliases = [null!] }]
            },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        await WriteAsync(document);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync());
        if (scenario == "duplicate viewer")
        {
            Assert.Contains("repeats a module asset identity", failure.Message, StringComparison.Ordinal);
        }
        else if (scenario == "viewer exceeds byte limit")
        {
            Assert.Contains("invalid or oversized module asset inventory", failure.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RejectsAnErrorFromAnEnabledFenceDuringStrictExport()
    {
        var diagnostic = new AppSurfaceDocsProjectHandoffDiagnostic(
            "appsurfacedocs.markdown_fence.likec4.unknown_view",
            "Error",
            "MarkdownHarvester",
            "The view is missing.",
            "The model lacks that view.",
            "Correct the view ID.");
        await WriteAsync(CreateExport([diagnostic]));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(strict: true));

        Assert.Contains("strict", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("999")]
    public async Task RejectsUnrecognizedSeverityBeforeApplyingStrictPolicy(string severity)
    {
        var diagnostic = new AppSurfaceDocsProjectHandoffDiagnostic(
            "appsurfacedocs.markdown_fence.likec4.unknown_view", severity, "MarkdownHarvester",
            "The view is missing.", "The model lacks that view.", "Correct the view ID.");
        await WriteAsync(CreateExport([diagnostic]));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(strict: true));

        Assert.Contains("unknown diagnostic severity", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsANullDiagnosticCodeAsAnIncompleteRecordDuringStrictExport()
    {
        var diagnostic = new AppSurfaceDocsProjectHandoffDiagnostic(
            null!, "Error", "MarkdownHarvester",
            "The view is missing.", "The model lacks that view.", "Correct the view ID.");
        await WriteAsync(CreateExport([diagnostic]));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(strict: true));

        Assert.Contains("incomplete route, concept, or diagnostic records", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("appsurfacedocs.python.missing_include", "PythonDocHarvester")]
    [InlineData("appsurfacedocs.markdown_fence.likec4.unknown_view", "MarkdownHarvester")]
    public async Task PreservesHarvestWarningsDuringStrictExport(string code, string harvester)
    {
        var diagnostic = new AppSurfaceDocsProjectHandoffDiagnostic(
            code, "Warning", harvester,
            "The harvester reported a warning.", "An expected source was missing.",
            "Check the configured documentation sources.");
        await WriteAsync(CreateExport([diagnostic]));

        var receipt = await ReadAsync(strict: true);

        var export = Assert.IsType<AppSurfaceDocsProjectExportData>(receipt.Export);
        Assert.Equal(
            new DocHarvestDiagnostic(
                diagnostic.Code, DocHarvestDiagnosticSeverity.Warning, diagnostic.HarvesterType,
                diagnostic.Problem, diagnostic.Cause, diagnostic.Fix),
            Assert.Single(export.RouteManifest.Diagnostics));
    }

    [Fact]
    public async Task RejectsALauncherWithoutAPrivateHandoffPath()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceDocsProjectHandoffReader.ReadAsync(
                new FakeDocsProjectHostProcess(string.Empty), "preview", null, false, CancellationToken.None));

        Assert.Contains("private handoff path", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RejectsASymbolicLinkEvenWhenTheTargetContainsAValidReceipt()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var target = TestPathUtils.PathUnder(_root.FullName, "outside-handoff.json");
        var document = AppSurfaceDocsProjectHandoffDocument.CreatePreview("run", "default", "/docs");
        await File.WriteAllBytesAsync(target, document.SerializeForOrigin(Origin));
        File.CreateSymbolicLink(HandoffPath, target);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync("preview"));

        Assert.Contains("symbolic link", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadsAReceiptAtomicallyPublishedAfterTheChildStarts()
    {
        var staged = TestPathUtils.PathUnder(_root.FullName, "handoff.pending");
        var document = AppSurfaceDocsProjectHandoffDocument.CreatePreview("run", "default", "/docs");
        await File.WriteAllBytesAsync(staged, document.SerializeForOrigin(Origin));

        var pending = ReadAsync("preview");
        Assert.False(pending.IsCompleted);
        File.Move(staged, HandoffPath);

        var actual = await pending;
        Assert.Equal(new AppSurfaceDocsProjectHandoff(Origin, document.DocsRootPath, Export: null), actual);
    }

    [Fact]
    public async Task StopsWhenTheChildExitsWithoutItsReceipt()
    {
        var process = new FakeDocsProjectHostProcess(HandoffPath) { HasExited = true };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceDocsProjectHandoffReader.ReadAsync(process, "export", null, true, CancellationToken.None));

        Assert.Contains("exited", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StopsOnCancellationWhileAwaitingAReceipt()
    {
        using var cancellation = new CancellationTokenSource();
        var read = AppSurfaceDocsProjectHandoffReader.ReadAsync(
            new FakeDocsProjectHostProcess(HandoffPath), "export", null, true, cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    private Task<AppSurfaceDocsProjectHandoff> ReadAsync(string mode = "export", string? instance = null, bool strict = false) =>
        AppSurfaceDocsProjectHandoffReader.ReadAsync(
            new FakeDocsProjectHostProcess(HandoffPath), mode, instance, strict, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

    private Task WriteAsync(AppSurfaceDocsProjectHandoffDocument document) =>
        File.WriteAllBytesAsync(HandoffPath, document.SerializeForOrigin(Origin));

    private static AppSurfaceDocsProjectHandoffDocument CreateExport(
        IReadOnlyList<AppSurfaceDocsProjectHandoffDiagnostic>? diagnostics = null,
        string? contentType = "text/javascript")
    {
        AppSurfaceDocsProjectHandoffRoute[] routes =
        [
            new("README.md", "", "/docs", [], [], true),
            new("Guide.md", "/docs/guide", "/docs/guide", [], [], true)
        ];
        AppSurfaceDocsProjectHandoffConcept[] concepts = [new("/docs/guide", "en", "guide", "Guide", false, false)];
        AppSurfaceDocsProjectHandoffAsset[] assets =
        [
            new("likec4", "viewer", "/docs/_fence-assets/likec4/viewer.js", 23, new string('e', 64), contentType!)
        ];
        diagnostics ??= [];
        var snapshot = AppSurfaceDocsProjectHandoffV1Digest.ComputeSnapshotId("/docs", "/docs", routes, concepts, diagnostics, assets);
        var generation = AppSurfaceDocsProjectHandoffV1Digest.ComputeGenerationId(assets);
        return new AppSurfaceDocsProjectHandoffDocument(
            SchemaVersion: AppSurfaceDocsProjectHandoffService.SchemaVersion,
            Mode: AppSurfaceDocsProjectHandoffService.ExportMode,
            RunId: "run",
            InstanceName: "default",
            DocsRootPath: "/docs",
            RouteRootPath: "/docs",
            SnapshotId: snapshot,
            AssetGenerationId: generation,
            ExportEligible: true,
            Rejection: null,
            Routes: routes,
            Concepts: concepts,
            Diagnostics: diagnostics,
            Assets: assets,
            MaxRewrittenFileSizeBytes: 4096);
    }

    private static AppSurfaceDocsProjectHandoffDocument RecomputeDigests(
        AppSurfaceDocsProjectHandoffDocument document)
    {
        var snapshot = AppSurfaceDocsProjectHandoffV1Digest.ComputeSnapshotId(
            document.DocsRootPath!,
            document.RouteRootPath!,
            document.Routes!,
            document.Concepts!,
            document.Diagnostics!,
            document.Assets!);
        var generation = AppSurfaceDocsProjectHandoffV1Digest.ComputeGenerationId(document.Assets!);
        return document with { SnapshotId = snapshot, AssetGenerationId = generation };
    }

    public void Dispose() => _root.Delete(recursive: true);
}
