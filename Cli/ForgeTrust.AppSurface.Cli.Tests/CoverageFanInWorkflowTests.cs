using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-workflow")]
public sealed class CoverageFanInWorkflowTests(CoverageFanInWorkflowTests.FaultInputs inputs)
    : IClassFixture<CoverageFanInWorkflowTests.FaultInputs>
{
    [Fact]
    public async Task FailedFixtureSetupRestoresTheActiveStoreAndRemovesOnlyItsOwnTree()
    {
        using var owner = new Fixture();
        var failed = new Fixture();
        var error = new IOException("Fixture setup failed.");

        var thrown = await Assert.ThrowsAsync<IOException>(() =>
            CoverageFanInFixture.PrepareAsync(failed, _ => Task.FromException(error)));

        Assert.Same(error, thrown);
        Assert.False(Directory.Exists(failed.Temp.Path));
        Assert.True(Directory.Exists(owner.Temp.Path));
        Assert.Equal(owner.StoreHome, Environment.GetEnvironmentVariable("APPSURFACE_ARTIFACT_HOME"));
    }

    [Fact]
    public void RetainedBaselineDisposalLeavesTheNextStoreActive()
    {
        var baseline = new Fixture();
        baseline.ReleaseArtifactHome();
        using var next = new Fixture();

        baseline.Dispose();

        Assert.False(Directory.Exists(baseline.Temp.Path));
        Assert.Equal(next.StoreHome, Environment.GetEnvironmentVariable("APPSURFACE_ARTIFACT_HOME"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeCaptureUsesOriginalOwnersAndCannotInflatePatchAcceptance(bool provideNormalizedCompatibilityInput)
    {
        using var fixture = await inputs.CreateFixtureAsync(isolateRepository: true);
        await fixture.SelectPatch();
        var supplement = new CoverageSupplement("native", Fixture.CurrentPlatform, "Category=fast");
        fixture.SetSupplements([supplement]);
        var raw = CollectorOwnerReport();
        raw.Save(fixture.Report);
        var original = Path.Join(Path.GetDirectoryName(fixture.Report)!, "original.xml");
        raw.Save(original);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        var normalized = new System.Xml.Linq.XDocument(raw);
        SwapCollectorOwners(normalized);
        normalized.Save(fixture.Report);
        var native = Path.Join(fixture.Temp.Path, "native");
        var captured = await CoverageFanIn.CaptureAsync(new(fixture.Policy, fixture.Repository, native, supplement.Id,
            CoveragePath: provideNormalizedCompatibilityInput ? fixture.Report : null, RawCoveragePath: original));
        Assert.Equal(CoverageOperationOutcome.Succeeded, captured.Outcome);
        Assert.Equal(File.ReadAllBytes(original), File.ReadAllBytes(Path.Join(native, "collector.cobertura.xml")));
        var projection = System.Xml.Linq.XDocument.Load(Path.Join(native, "coverage.cobertura.xml"));
        Assert.Equal("98", projection.Root!.Attribute("branches-covered")!.Value);
        Assert.Equal("0", projection.Descendants("class").Single(c => c.Attribute("name")!.Value == "A")
            .Element("lines")!.Element("line")!.Attribute("hits")!.Value);
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.ComposeAsync(fixture.Compose() with { SupplementaryCaptureDirectories = [native] })).Outcome);

        var accepted = await CoverageFanIn.AcceptAsync(fixture.Accept() with { SupplementaryCaptureDirectories = [native] });

        Assert.Equal(CoverageOperationOutcome.Rejected, accepted.Outcome);
        Assert.Contains(accepted.Diagnostics, d => d.Code == "ASCOV307");
        Assert.False(accepted.Accepted);
        Assert.False(accepted.Verified);
        Assert.True(accepted.Effects.GenerationCommitted);
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "acceptance.json")));
        using var gate = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "composed-gate.json")));
        Assert.Equal(2, gate.RootElement.GetProperty("patchBranch").GetProperty("covered").GetInt32());
        Assert.Equal(4, gate.RootElement.GetProperty("patchBranch").GetProperty("measurable").GetInt32());
        Assert.Equal(CoverageOperationOutcome.Rejected,
            (await CoverageFanIn.VerifyAsync(fixture.Verify() with { SupplementaryCaptureDirectories = [native] })).Outcome);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("class-swap")]
    [InlineData("duplicate")]
    [InlineData("method-owner")]
    [InlineData("summary")]
    public async Task PortableSingleV2CaptureRequiresExactOriginalProjectionDespiteMatchingTransportHashes(string mutation)
    {
        using var fixture = await inputs.CreateFixtureAsync();
        var supplement = new CoverageSupplement("native", Fixture.CurrentPlatform, "Category=fast");
        fixture.SetSupplements([supplement]);
        var raw = CollectorOwnerReport();
        raw.Descendants("class").First().Add(new System.Xml.Linq.XElement("methods",
            new System.Xml.Linq.XElement("method", new System.Xml.Linq.XAttribute("name", "Run"),
                new System.Xml.Linq.XAttribute("signature", "()"),
                new System.Xml.Linq.XElement("lines", new System.Xml.Linq.XElement("line",
                    new System.Xml.Linq.XAttribute("number", 1), new System.Xml.Linq.XAttribute("hits", 0))))));
        raw.Save(fixture.Report);
        var capture = await fixture.CaptureSupplement(supplement, "native");
        var transported = fixture.CopyDirectory(capture, "transport");
        var path = Path.Join(transported, "coverage.cobertura.xml");
        var projection = System.Xml.Linq.XDocument.Load(path);
        var owners = projection.Descendants("class").Where(c => c.Attribute("name")!.Value is "A" or "B").ToArray();
        switch (mutation)
        {
            case "class-swap": SwapCollectorOwners(projection); break;
            case "duplicate":
                owners[0].Element("lines")!.Add(new System.Xml.Linq.XElement(owners[1].Element("lines")!.Element("line")!));
                projection.Root!.SetAttributeValue("lines-valid", 51);
                projection.Root.SetAttributeValue("lines-covered", 50);
                projection.Root.SetAttributeValue("branches-valid", 102);
                projection.Root.SetAttributeValue("branches-covered", 100);
                break;
            case "method-owner":
                var methods = owners[0].Element("methods")!;
                methods.Remove(); owners[1].AddFirst(methods);
                break;
            case "summary": projection.Root!.SetAttributeValue("branches-covered", 100); break;
        }
        projection.Save(path);
        var manifestPath = Path.Join(transported, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllBytes(manifestPath))!;
        manifest["files"]!["coverage.cobertura.xml"] = Hash(File.ReadAllBytes(path));
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        var before = Snapshot(transported);
        var output = Path.Join(fixture.Temp.Path, "imported");

        var result = await CoverageFanIn.CaptureAsync(new(fixture.Policy, fixture.Repository, output, supplement.Id,
            ImportDirectory: transported, OriginalSourceRoot: manifest["sourceRoot"]!.GetValue<string>()));

        Assert.Equal(mutation == "exact" ? CoverageOperationOutcome.Succeeded : CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.Equal(before, Snapshot(transported));
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
        Assert.Equal(mutation == "exact", Directory.Exists(output));
        if (mutation == "exact")
            Assert.Equal(File.ReadAllBytes(Path.Join(transported, "collector.cobertura.xml")),
                File.ReadAllBytes(Path.Join(output, "collector.cobertura.xml")));
    }

    private static System.Xml.Linq.XDocument CollectorOwnerReport()
    {
        var report = System.Xml.Linq.XDocument.Parse("""
            <coverage lines-covered="49" lines-valid="50" branches-covered="98" branches-valid="100">
              <packages><package name="P"><classes>
                <class name="A" filename="src/Example.cs"><lines><line number="1" hits="0" branch="true" condition-coverage="0% (0/2)"/></lines></class>
                <class name="B" filename="src/Example.cs"><lines><line number="1" hits="1" branch="true" condition-coverage="100% (2/2)"/></lines></class>
                <class name="Other" filename="src/Example.cs"><lines/></class>
              </classes></package></packages>
            </coverage>
            """);
        report.Descendants("class").Last().Element("lines")!.Add(Enumerable.Range(2, 48).Select(n =>
            new System.Xml.Linq.XElement("line", new System.Xml.Linq.XAttribute("number", n),
                new System.Xml.Linq.XAttribute("hits", 1), new System.Xml.Linq.XAttribute("branch", "true"),
                new System.Xml.Linq.XAttribute("condition-coverage", "100% (2/2)"))));
        return report;
    }

    private static void SwapCollectorOwners(System.Xml.Linq.XDocument document)
    {
        var points = new[] { "A", "B" }.Select(name => document.Descendants("class")
            .Single(c => c.Attribute("name")!.Value == name).Element("lines")!.Element("line")!).ToArray();
        points[0].SetAttributeValue("hits", 1);
        points[0].SetAttributeValue("condition-coverage", "100% (2/2)");
        points[1].SetAttributeValue("hits", 0);
        points[1].SetAttributeValue("condition-coverage", "0% (0/2)");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task PublicAcceptBindsTheDeclaredPatchSnapshotBeforePublishing(bool matchingHash, bool uppercase)
    {
        using var fixture = await inputs.CreateFixtureAsync(isolateRepository: true);
        await fixture.SelectPatch();
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);
        var patch = await GitDiffReader.ReadDiffAsync(fixture.Repository, "HEAD^", CancellationToken.None);
        var expectedHash = Hash(System.Text.Encoding.UTF8.GetBytes(patch));

        var result = await CoverageFanIn.AcceptAsync(fixture.Accept() with
        { ExpectedPatchSha256 = matchingHash ? uppercase ? expectedHash.ToUpperInvariant() : expectedHash : new string('0', 64) });

        if (matchingHash)
        {
            Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
            Assert.True(result.Accepted);
            Assert.True(result.Verified);
            Assert.Equal("PatchAccepted", result.PatchOutcome);
            using var receipt = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "acceptance.json")));
            Assert.Equal(expectedHash, receipt.RootElement.GetProperty("diffSha256").GetString());
        }
        else
        {
            Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
            Assert.False(result.Accepted);
            Assert.False(result.Verified);
            Assert.False(result.Effects.OutputCreated);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "ASCOV302");
            Assert.False(Directory.Exists(fixture.Accepted));
        }
    }

    [Theory]
    [InlineData("capture")]
    [InlineData("compose")]
    [InlineData("accept")]
    public async Task ReplaceOwnedRejectsMissingOutputWithoutBlockingAFreshRetry(string operation)
    {
        using var fixture = await inputs.CreateFixtureAsync();
        if (operation != "capture")
            Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        if (operation == "accept")
            Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);
        var output = operation switch
        {
            "capture" => fixture.Captured,
            "compose" => fixture.Composed,
            "accept" => fixture.Accepted,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        ValueTask<CoverageFanInResult> Invoke(CoverageOutputMode mode) => operation switch
        {
            "capture" => CoverageFanIn.CaptureAsync(fixture.Capture() with { OutputMode = mode }),
            "compose" => CoverageFanIn.ComposeAsync(fixture.Compose() with { OutputMode = mode }),
            "accept" => CoverageFanIn.AcceptAsync(fixture.Accept() with { OutputMode = mode }),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        var refused = await Invoke(CoverageOutputMode.ReplaceOwned);

        Assert.Equal(CoverageOperationOutcome.Rejected, refused.Outcome);
        Assert.False(refused.Effects.OutputCreated);
        Assert.False(refused.Effects.GenerationCommitted);
        Assert.True(refused.Effects.CleanupComplete);
        Assert.False(Directory.Exists(output));
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await Invoke(CoverageOutputMode.Fresh)).Outcome);
        Assert.True(File.Exists(Path.Join(output, "generation.json")));
    }

    [Fact]
    public async Task OwnedAcceptanceReplacementRetainsNumericRejectionAndCanRecover()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.AcceptAsync(fixture.Accept())).Outcome);
        var original = File.ReadAllText(fixture.Report);
        File.WriteAllText(fixture.Report, original.Replace("hits=\"1\"", "hits=\"0\"", StringComparison.Ordinal)
            .Replace("lines-covered=\"1\"", "lines-covered=\"0\"", StringComparison.Ordinal)
            .Replace("line-rate=\"1\"", "line-rate=\"0\"", StringComparison.Ordinal));
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.CaptureAsync(fixture.Capture() with { OutputMode = CoverageOutputMode.ReplaceOwned })).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.ComposeAsync(fixture.Compose() with { OutputMode = CoverageOutputMode.ReplaceOwned })).Outcome);

        var refused = await CoverageFanIn.AcceptAsync(fixture.Accept() with { OutputMode = CoverageOutputMode.ReplaceOwned });

        Assert.Equal(CoverageOperationOutcome.Rejected, refused.Outcome);
        Assert.Contains(refused.Diagnostics, diagnostic => diagnostic.Code == "ASCOV307");
        Assert.False(refused.Accepted);
        Assert.False(refused.Verified);
        Assert.False(refused.Effects.OutputCreated);
        Assert.True(refused.Effects.GenerationCommitted);
        Assert.True(refused.Effects.CleanupComplete);
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "primary-gate.json")));
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "rejection.json")));
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "acceptance.json")));
        using (var marker = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Accepted, "generation.json"))))
            Assert.Equal("rejected-gates", marker.RootElement.GetProperty("stage").GetString());

        File.WriteAllText(fixture.Report, original);
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.CaptureAsync(fixture.Capture() with { OutputMode = CoverageOutputMode.ReplaceOwned })).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.ComposeAsync(fixture.Compose() with { OutputMode = CoverageOutputMode.ReplaceOwned })).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.AcceptAsync(fixture.Accept() with { OutputMode = CoverageOutputMode.ReplaceOwned })).Outcome);
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "rejection.json")));
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.VerifyAsync(fixture.Verify())).Outcome);
    }

    [Fact]
    public async Task PublicWorkflowKeepsCaptureCompositionBaselineAcceptanceAndReadOnlyValiditySeparate()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        var capture = await CoverageFanIn.CaptureAsync(fixture.Capture());
        Assert.Equal(CoverageOperationOutcome.Succeeded, capture.Outcome);
        Assert.False(capture.Accepted); Assert.False(capture.Verified);
        Assert.Equal(CoverageObservation.TrustedProducer, capture.Observation);
        var composition = await CoverageFanIn.ComposeAsync(fixture.Compose());
        Assert.Equal(CoverageOperationOutcome.Succeeded, composition.Outcome);
        Assert.False(composition.Accepted);
        var accepted = await CoverageFanIn.AcceptAsync(fixture.Accept());
        Assert.Equal(CoverageOperationOutcome.Succeeded, accepted.Outcome);
        Assert.True(accepted.Accepted); Assert.True(accepted.Verified);
        Assert.True(accepted.Effects.GenerationCommitted); Assert.True(accepted.Effects.CleanupComplete);
        Assert.Equal("PatchNotRequested", accepted.PatchOutcome);
        var compositionReceipt = await File.ReadAllBytesAsync(TestPathUtils.PathUnder(fixture.Composed, "verification.json"));
        using var acceptanceReceipt = JsonDocument.Parse(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(fixture.Accepted, "acceptance.json")));
        Assert.Equal(Hash(compositionReceipt), acceptanceReceipt.RootElement.GetProperty("compositionReceiptSha256").GetString());
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "composed-gate.json")));
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "primary-gate.md")));
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "composed-gate.md")));
        var before = Directory.GetFiles(fixture.Temp.Path, "*", SearchOption.AllDirectories)
            .ToDictionary(x => x, x => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(x))));
        var verified = await CoverageFanIn.VerifyAsync(fixture.Verify());
        Assert.Equal(CoverageOperationOutcome.Succeeded, verified.Outcome);
        Assert.True(verified.Verified); Assert.False(verified.Accepted);
        Assert.False(verified.Effects.OutputCreated); Assert.False(verified.Effects.GenerationCommitted);
        Assert.Equal(before.Count, Directory.GetFiles(fixture.Temp.Path, "*", SearchOption.AllDirectories).Length);
        foreach (var (path, hash) in before)
            Assert.Equal(hash, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
    }

    [Fact]
    public async Task PublicCaptureRejectsFailedInventoryBeforeOutputMutationAndPreservesProducerBytes()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        File.WriteAllText(fixture.Timings, """{"configuration":"Release","coverageDriver":"collector","merge":{"exitCode":0},"artifacts":{"coverageFiles":1},"projects":[{"project":"checks/Verification.csproj","exitCode":1,"executionStatus":"completed","coverageArtifactStatus":"produced"}]}""");
        var before = File.ReadAllBytes(fixture.Report);
        var result = await CoverageFanIn.CaptureAsync(fixture.Capture());
        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted); Assert.False(result.Effects.OutputCreated);
        Assert.False(Directory.Exists(fixture.Captured));
        Assert.Equal(before, File.ReadAllBytes(fixture.Report));
    }

    [Fact]
    public async Task DirtyOrMismatchedSourceCannotBeCapturedAndDiagnosticsDoNotEchoSecretInput()
    {
        using var fixture = await inputs.CreateFixtureAsync(isolateRepository: true);
        File.WriteAllText(Path.Join(fixture.Repository, "untracked-secret-token.txt"), "do-not-print-secret");
        var result = await CoverageFanIn.CaptureAsync(fixture.Capture());
        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(Directory.Exists(fixture.Captured));
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(result), StringComparison.OrdinalIgnoreCase);
        File.Delete(Path.Join(fixture.Repository, "untracked-secret-token.txt"));
        var tracked = Path.Join(fixture.Repository, "checks", "Verification.csproj");
        var original = File.ReadAllBytes(tracked);
        File.AppendAllText(tracked, "<!-- tracked edit -->");
        Assert.Equal(CoverageOperationOutcome.Rejected, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        File.WriteAllBytes(tracked, original);
        var changed = fixture.Capture() with { Policy = fixture.Policy with { Source = fixture.Policy.Source with { Tree = new string('0', 40) } } };
        Assert.Equal(CoverageOperationOutcome.Rejected, (await CoverageFanIn.CaptureAsync(changed)).Outcome);
    }

    [Fact]
    public async Task PreCancellationAndMissingCaptureSetCannotCreateSuccessfulGeneration()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var cancelled = await CoverageFanIn.CaptureAsync(fixture.Capture(), cancellation.Token);
        Assert.Equal(CoverageOperationOutcome.Cancelled, cancelled.Outcome);
        Assert.False(Directory.Exists(fixture.Captured));
        Assert.Equal(CoverageOperationOutcome.Rejected, (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);
        Assert.False(Directory.Exists(fixture.Composed));
    }

    [Fact]
    public async Task ChangedCaptureOrCompositionCannotUseAnOlderAcceptance()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.AcceptAsync(fixture.Accept())).Outcome);
        var path = Path.Join(fixture.Composed, "coverage.cobertura.xml");
        var original = File.ReadAllText(path);
        File.WriteAllText(path, original.Replace("hits=\"1\"", "hits=\"0\"", StringComparison.Ordinal));
        var verify = await CoverageFanIn.VerifyAsync(fixture.Verify());
        Assert.NotEqual(CoverageOperationOutcome.Succeeded, verify.Outcome);
        Assert.False(verify.Verified); Assert.False(verify.Accepted);
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "acceptance.json")));
    }

    [Fact]
    public async Task OwnedReplacementReportsEffectsWithoutClaimingCreationOfAnExistingOutput()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        var next = await CoverageFanIn.CaptureAsync(fixture.Capture() with { OutputMode = CoverageOutputMode.ReplaceOwned });
        Assert.Equal(CoverageOperationOutcome.Succeeded, next.Outcome);
        Assert.False(next.Effects.OutputCreated);
        Assert.True(next.Effects.GenerationCommitted);
        Assert.True(next.Effects.CleanupComplete);
    }

    [Fact]
    public async Task ExplicitImportPreservesProducerObservationAndHasFreshReceivingCustody()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        var first = await CoverageFanIn.CaptureAsync(fixture.Capture());
        Assert.Equal(CoverageOperationOutcome.Succeeded, first.Outcome);
        var sourceMarkerPath = Path.Join(fixture.Captured, CoverageFanInIO.CompletionName);
        var sourceMarker = JsonNode.Parse(File.ReadAllBytes(sourceMarkerPath))!.AsObject();
        sourceMarker["generation"] = "transport-metadata-is-not-local-custody";
        File.WriteAllText(sourceMarkerPath, sourceMarker.ToJsonString());
        var sourceManifestPath = TestPathUtils.PathUnder(fixture.Captured, "manifest.json");
        await File.AppendAllTextAsync(sourceManifestPath, "\n  ");
        var sourceManifestBytes = await File.ReadAllBytesAsync(sourceManifestPath);
        var receiving = Path.Join(fixture.Temp.Path, "receiving");
        var imported = await CoverageFanIn.CaptureAsync(new(fixture.Policy, fixture.Repository, receiving, "primary",
            ImportDirectory: fixture.Captured,
            OriginalSourceRoot: ForgeTrust.AppSurface.Evidence.Coverage.CoverageRunOutputLease.NormalizePlatformPath(fixture.Repository)));
        Assert.Equal(CoverageOperationOutcome.Succeeded, imported.Outcome);
        Assert.True(imported.Effects.Imported);
        Assert.Equal(CoverageObservation.TrustedProducer, imported.Observation);
        Assert.NotEqual(first.Effects.Generation, imported.Effects.Generation);
        Assert.Equal(sourceManifestBytes, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(receiving, "manifest.json")));
        var receivingMarker = JsonNode.Parse(File.ReadAllBytes(Path.Join(receiving, CoverageFanInIO.CompletionName)))!.AsObject();
        Assert.Equal(imported.Effects.Generation, receivingMarker["generation"]!.GetValue<string>());
        Assert.Equal("imported", receivingMarker["materialization"]!.GetValue<string>());
        Assert.NotEqual(sourceMarker["physicalIdentity"]!.GetValue<string>(),
            receivingMarker["physicalIdentity"]!.GetValue<string>());
        using (var store = CoverageArtifactStore.OpenReadOnly())
            Assert.Equal(imported.Effects.Generation, store.GetCurrentRun(receiving)?.ManifestBase.RunId);
        var composition = fixture.Compose() with { PrimaryCaptureDirectory = receiving };
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(composition)).Outcome);
        var accepted = await CoverageFanIn.AcceptAsync(fixture.Accept() with { PrimaryCaptureDirectory = receiving });
        Assert.Equal(CoverageOperationOutcome.Succeeded, accepted.Outcome);
        Assert.True(accepted.Effects.Imported);
        Assert.Equal(CoverageObservation.TrustedProducer, accepted.Observation);
        Assert.True(accepted.Accepted);
    }

    [Theory]
    [InlineData("schemaVersion")]
    [InlineData("stage")]
    [InlineData("policyDigest")]
    [InlineData("physicalIdentity")]
    [InlineData("materialization")]
    [InlineData("generation")]
    [InlineData("operationId")]
    public async Task PublicComposeRejectsCaptureWithInvalidLocalGenerationBinding(string field)
    {
        using var fixture = await inputs.CreateAsync(Through.Capture);
        var markerPath = TestPathUtils.PathUnder(fixture.Captured, CoverageFanInIO.CompletionName);
        MutateGenerationMarker(markerPath, field);
        var captureAfterMutation = Snapshot(fixture.Captured);

        var result = await CoverageFanIn.ComposeAsync(fixture.Compose());

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Effects.OutputCreated);
        Assert.False(result.Effects.GenerationCommitted);
        Assert.False(Directory.Exists(fixture.Composed));
        Assert.Equal(captureAfterMutation, Snapshot(fixture.Captured));
    }

    [Theory]
    [InlineData("schemaVersion")]
    [InlineData("stage")]
    [InlineData("policyDigest")]
    [InlineData("physicalIdentity")]
    [InlineData("materialization")]
    [InlineData("generation")]
    [InlineData("operationId")]
    public async Task PublicAcceptRejectsCompositionWithInvalidGenerationBinding(string field)
    {
        using var fixture = await inputs.CreateAsync(Through.Composition);
        var markerPath = TestPathUtils.PathUnder(fixture.Composed, CoverageFanInIO.CompletionName);
        MutateGenerationMarker(markerPath, field);
        var compositionAfterMutation = Snapshot(fixture.Composed);

        var result = await CoverageFanIn.AcceptAsync(fixture.Accept());

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
        Assert.False(result.Effects.OutputCreated);
        Assert.False(result.Effects.GenerationCommitted);
        Assert.False(Directory.Exists(fixture.Accepted));
        Assert.Equal(compositionAfterMutation, Snapshot(fixture.Composed));
    }

    [Fact]
    public async Task HistoricalAcceptanceCannotBeReadAsCurrentRunOrRelabeledByImport()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);
        var replay = await CoverageFanIn.AcceptAsync(fixture.Accept() with { EvaluationIntent = CoverageEvaluationIntent.HistoricalReplay });
        Assert.Equal(CoverageOperationOutcome.Succeeded, replay.Outcome);
        Assert.Equal(CoverageEvaluationIntent.HistoricalReplay, replay.EvaluationIntent);
        Assert.NotEqual(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.VerifyAsync(fixture.Verify())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.VerifyAsync(fixture.Verify() with
        { EvaluationIntent = CoverageEvaluationIntent.HistoricalReplay })).Outcome);
        var changedRun = fixture.Policy with { Run = fixture.Policy.Run with { RunId = "relabelled" } };
        var receiving = Path.Join(fixture.Temp.Path, "receiving");
        var recertify = await CoverageFanIn.CaptureAsync(new(changedRun, fixture.Repository, receiving, "primary",
            ImportDirectory: fixture.Captured,
            OriginalSourceRoot: ForgeTrust.AppSurface.Evidence.Coverage.CoverageRunOutputLease.NormalizePlatformPath(fixture.Repository)));
        Assert.Equal(CoverageOperationOutcome.Rejected, recertify.Outcome);
        Assert.False(Directory.Exists(receiving));
    }

    [Fact]
    public async Task PatchAcceptanceUsesOneExactDiffAndRejectsAChangedExpectedBase()
    {
        using var fixture = await inputs.CreateFixtureAsync(isolateRepository: true);
        await fixture.SelectPatch();
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);
        var accepted = await CoverageFanIn.AcceptAsync(fixture.Accept());
        Assert.Equal(CoverageOperationOutcome.Succeeded, accepted.Outcome);
        Assert.Equal("PatchAccepted", accepted.PatchOutcome);
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "diff.patch")));
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "primary-gate.md")));
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "composed-gate.md")));
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.VerifyAsync(fixture.Verify())).Outcome);
        var missingDiff = fixture.Policy with { Gate = fixture.Policy.Gate with { DiffBase = "missing-ref" } };
        Assert.NotEqual(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.VerifyAsync(fixture.Verify() with { Policy = missingDiff })).Outcome);
    }

    [Fact]
    public async Task SourceIdentityDoesNotExecuteRepositoryConfiguredFsmonitor()
    {
        using var fixture = await inputs.CreateFixtureAsync(isolateRepository: true);
        var marker = await fixture.ConfigureFsmonitor();
        Assert.True(File.Exists(marker)); // Prove this Git installation invokes the configured test hook.
        File.Delete(marker);

        var result = await CoverageFanIn.CaptureAsync(fixture.Capture());

        Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task PatchLargerThanJsonBudgetCanBeAcceptedVerifiedAndReplaced()
    {
        using var fixture = await inputs.CreateFixtureAsync(isolateRepository: true);
        await fixture.SelectPatch("public class Example { /*" + new string('x', 1024 * 1024) + "*/ }\n");
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);

        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.AcceptAsync(fixture.Accept())).Outcome);
        Assert.True(new FileInfo(Path.Join(fixture.Accepted, "diff.patch")).Length > new CoverageOperationLimits().JsonBytes);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.VerifyAsync(fixture.Verify())).Outcome);

        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.AcceptAsync(fixture.Accept() with { OutputMode = CoverageOutputMode.ReplaceOwned })).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.VerifyAsync(fixture.Verify())).Outcome);
    }

    [Fact]
    public async Task NumericFailureRetainsRejectedGateReportsWithoutAnAcceptanceReceipt()
    {
        using var fixture = await inputs.CreateFixtureAsync(isolateRepository: true);
        await fixture.SelectPatch();
        File.WriteAllText(fixture.Report, File.ReadAllText(fixture.Report).Replace("hits=\"1\"", "hits=\"0\"", StringComparison.Ordinal)
            .Replace("lines-covered=\"1\"", "lines-covered=\"0\"", StringComparison.Ordinal)
            .Replace("line-rate=\"1\"", "line-rate=\"0\"", StringComparison.Ordinal));
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);
        var rejected = await CoverageFanIn.AcceptAsync(fixture.Accept());
        Assert.Equal(CoverageOperationOutcome.Rejected, rejected.Outcome);
        Assert.False(rejected.Accepted); Assert.False(rejected.Verified);
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "primary-gate.json")));
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "primary-gate.md")));
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "composed-gate.md")));
        Assert.True(File.Exists(Path.Join(fixture.Accepted, "rejection.json")));
        Assert.False(File.Exists(Path.Join(fixture.Accepted, "acceptance.json")));
        Assert.Equal("NotEvaluated", rejected.PatchOutcome);
    }

    [Fact]
    public async Task PublicComposeRejectsMissingExtraAndDuplicateSupplementSets()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        var supplements = new[]
        {
            new CoverageSupplement("native-a", Fixture.CurrentPlatform, "Category=fast"),
            new CoverageSupplement("native-b", Fixture.CurrentPlatform, "Category=slow")
        };
        fixture.SetSupplements(supplements);
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        var first = await fixture.CaptureSupplement(supplements[0], "supplement-a");
        var firstDuplicate = await fixture.CaptureSupplement(supplements[0], "supplement-a-copy");
        var second = await fixture.CaptureSupplement(supplements[1], "supplement-b");

        var invalidSets = new (string Name, string[] Paths)[]
        {
            ("missing", [first]),
            ("extra", [first, second, firstDuplicate]),
            ("duplicate", [first, firstDuplicate])
        };
        foreach (var (name, paths) in invalidSets)
        {
            var output = Path.Join(fixture.Temp.Path, "composition-" + name);
            var result = await CoverageFanIn.ComposeAsync(fixture.Compose() with
            {
                SupplementaryCaptureDirectories = paths,
                OutputDirectory = output
            });

            Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
            Assert.False(result.Accepted);
            Assert.False(result.Verified);
            Assert.False(result.Effects.OutputCreated);
            Assert.False(Directory.Exists(output));
        }
    }

    [Fact]
    public async Task PublicImportRejectsManifestIdentityHashAndRehashedInvalidTimingMutations()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);

        var mutations = new (string Name, Action<JsonObject> Mutate)[]
        {
            ("scope", manifest => manifest["scope"] = "native"),
            ("policy-encoding", manifest => manifest["policyEncoding"] = "unknown"),
            ("run", manifest => manifest["run"]!["attempt"] = 99),
            ("observation", manifest => manifest["observation"] = "ImportedExecution"),
            ("blank-root", manifest => manifest["sourceRoot"] = " "),
            ("relative-root", manifest => manifest["sourceRoot"] = "relative"),
            ("short-root", manifest => manifest["sourceRoot"] = "C:"),
            ("invalid-drive", manifest => manifest["sourceRoot"] = "0:/repo"),
            ("invalid-drive-separator", manifest => manifest["sourceRoot"] = "C:repo"),
            ("null-root", manifest => manifest["sourceRoot"] = null),
            ("source", manifest => manifest["source"]!["commit"] = new string('a', 40)),
            ("sdk", manifest => manifest["source"]!["sdk"] = "different-sdk"),
            ("configuration", manifest => manifest["source"]!["configuration"] = "Debug"),
            ("policy", manifest => manifest["policy"]!["gate"]!["minLine"] = 94),
            ("policy-digest", manifest => manifest["policyDigest"] = new string('0', 64)),
            ("producer", manifest => manifest["producerId"] = "unexpected"),
            ("hash", manifest => manifest["files"]!["coverage.cobertura.xml"] = new string('0', 64))
        };
        foreach (var (name, mutate) in mutations)
            await AssertImportRejected(fixture, fixture.Captured, "primary", name, mutate);

        await AssertImportRejected(fixture, fixture.Captured, "primary", "timings-rehashed", null,
            invalidateAndRehashTimings: true);
    }

    [Fact]
    public async Task PublicImportRejectsSupplementPlatformAndFilterMismatches()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        var supplement = new CoverageSupplement("native", Fixture.CurrentPlatform, "Category=fast");
        fixture.SetSupplements([supplement]);
        var capture = await fixture.CaptureSupplement(supplement, "native-capture");

        await AssertImportRejected(fixture, capture, supplement.Id, "platform",
            manifest => manifest["platform"] = "other-platform");
        await AssertImportRejected(fixture, capture, supplement.Id, "filter",
            manifest => manifest["filter"] = "Category=other");
    }

    [Fact]
    public async Task PublicImportRejectsOriginalSourceSchemaAndUnknownFileMismatches()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);

        await AssertImportRejected(fixture, fixture.Captured, "primary", "schema",
            manifest => manifest["schemaVersion"] = 1);
        await AssertImportRejected(fixture, fixture.Captured, "primary", "unknown-file", null,
            addUnknownFile: true);
        await AssertImportRejected(fixture, fixture.Captured, "primary", "original-source",
            null, originalSourceRoot: Path.Join(fixture.Temp.Path, "different-source-root"));
    }

    [Fact]
    public async Task InvalidNewCaptureReplacementLeavesPriorGenerationUntouched()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        var before = Snapshot(fixture.Captured);
        var validTimings = File.ReadAllBytes(fixture.Timings);
        try
        {
            File.WriteAllText(fixture.Timings, """{"configuration":"Debug","coverageDriver":"collector","merge":{"exitCode":0},"artifacts":{"coverageFiles":1},"projects":[{"project":"checks/Verification.csproj","exitCode":0,"executionStatus":"completed","coverageArtifactStatus":"produced"}]}""");
            var result = await CoverageFanIn.CaptureAsync(fixture.Capture() with
            {
                OutputMode = CoverageOutputMode.ReplaceOwned
            });

            Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
            Assert.False(result.Accepted);
            Assert.False(result.Effects.GenerationCommitted);
            Assert.False(result.Effects.OutputCreated);
            Assert.Equal(before, Snapshot(fixture.Captured));
        }
        finally
        {
            File.WriteAllBytes(fixture.Timings, validTimings);
        }
    }

    [Fact]
    public async Task PublicVerifyRejectsTamperedAcceptedGateAndGenerationBinding()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.AcceptAsync(fixture.Accept())).Outcome);

        var gatePath = Path.Join(fixture.Accepted, "primary-gate.json");
        var originalGate = File.ReadAllBytes(gatePath);
        var gate = JsonNode.Parse(originalGate)!.AsObject();
        gate["passed"] = false;
        File.WriteAllText(gatePath, gate.ToJsonString());
        AssertVerifyRejected(await CoverageFanIn.VerifyAsync(fixture.Verify()));
        File.WriteAllBytes(gatePath, originalGate);

        var generationPath = Path.Join(fixture.Accepted, "generation.json");
        var marker = JsonNode.Parse(File.ReadAllBytes(generationPath))!.AsObject();
        marker["generation"] = Guid.NewGuid().ToString("N");
        File.WriteAllText(generationPath, marker.ToJsonString());
        AssertVerifyRejected(await CoverageFanIn.VerifyAsync(fixture.Verify()));
    }

    [Theory]
    [InlineData("schemaVersion")]
    [InlineData("stage")]
    [InlineData("policyDigest")]
    [InlineData("physicalIdentity")]
    [InlineData("materialization")]
    [InlineData("generation")]
    [InlineData("operationId")]
    public async Task PublicVerifyRejectsEachInvalidCompletionBindingWithoutChangingCustody(string field)
    {
        using var fixture = await inputs.CreateAsync(Through.Acceptance);
        var markerPath = TestPathUtils.PathUnder(fixture.Accepted, CoverageFanInIO.CompletionName);
        MutateGenerationMarker(markerPath, field);
        var afterMutation = Snapshot(fixture.Accepted);

        var result = await CoverageFanIn.VerifyAsync(fixture.Verify());

        AssertVerifyRejected(result);
        Assert.Equal(afterMutation, Snapshot(fixture.Accepted));
    }

    [Fact]
    public async Task PublicVerifyRejectsCopiedGenerationWithoutAdoptingItsCustody()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.AcceptAsync(fixture.Accept())).Outcome);

        var copied = fixture.CopyDirectory(fixture.Accepted, "accepted-copy");
        var before = Snapshot(copied);
        var copiedRequest = fixture.Verify() with { AcceptedOutputDirectory = copied };

        AssertVerifyRejected(await CoverageFanIn.VerifyAsync(copiedRequest));

        Assert.Equal(before, Snapshot(copied));
        using var store = CoverageArtifactStore.OpenReadOnly();
        Assert.Null(store.GetCurrentRun(copied));
    }

    [Fact]
    public async Task PublicVerifyWithMissingCoordinationStoreCreatesNothing()
    {
        using var fixture = await inputs.CreateFixtureAsync();
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded,
            (await CoverageFanIn.AcceptAsync(fixture.Accept())).Outcome);
        Directory.Delete(fixture.StoreHome, recursive: true);
        var before = Snapshot(fixture.Temp.Path);

        var result = await CoverageFanIn.VerifyAsync(fixture.Verify());

        AssertVerifyRejected(result);
        Assert.False(Directory.Exists(fixture.StoreHome));
        Assert.Equal(before, Snapshot(fixture.Temp.Path));
    }

    private static void MutateGenerationMarker(string markerPath, string field)
    {
        var marker = JsonNode.Parse(File.ReadAllBytes(markerPath))!.AsObject();
        marker[field] = field switch
        {
            "schemaVersion" => 1,
            "stage" => "invalid-stage",
            "policyDigest" => new string('0', 64),
            "physicalIdentity" => "different-directory-identity",
            "materialization" => "unrecognized",
            "generation" or "operationId" => "not-a-guid",
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        File.WriteAllText(markerPath, marker.ToJsonString());
    }

    [Theory]
    [InlineData("schemaVersion", "1")]
    [InlineData("policyDigest", "\"other\"")]
    [InlineData("source.commit", "\"other\"")]
    [InlineData("run.attempt", "2")]
    [InlineData("coverageSha256", "\"other\"")]
    [InlineData("primarySha256", "\"other\"")]
    [InlineData("inputs", "[]")]
    [InlineData("inputs.0.manifestSha256", "\"other\"")]
    [InlineData("inputs.0.producerId", "\"other\"")]
    public async Task AcceptanceRejectsSelfConsistentlyPublishedCompositionFaults(string field, string value)
    {
        using var fixture = await inputs.CreateAsync(Through.Composition);
        // A producer can publish internally consistent hashes and custody for false semantic facts.
        // Acceptance must independently bind those facts to the original captures.
        await RepublishFault(fixture, fixture.Composed, "composition", "verification.json", field, value);
        var before = Snapshot(fixture.Composed);
        var result = await CoverageFanIn.AcceptAsync(fixture.Accept());
        AssertVerifyRejected(result);
        Assert.False(Directory.Exists(fixture.Accepted));
        Assert.Equal(before, Snapshot(fixture.Composed));
    }

    [Theory]
    [InlineData("schemaVersion", "1")]
    [InlineData("policyDigest", "\"other\"")]
    [InlineData("source.commit", "\"other\"")]
    [InlineData("run.attempt", "2")]
    [InlineData("evaluationIntent", "\"historicalReplay\"")]
    [InlineData("compositionReceiptSha256", "\"other\"")]
    [InlineData("primaryGateSha256", "\"other\"")]
    [InlineData("patchOutcome", "\"PatchNotRequested\"")]
    [InlineData("inputs", "[]")]
    [InlineData("composedGateSha256", "\"other\"")]
    [InlineData("diffSha256", "\"other\"")]
    public async Task VerificationRejectsSelfConsistentlyPublishedAcceptanceFaults(string field, string value)
    {
        using var fixture = await inputs.CreateAsync(Through.PatchAcceptance);
        await RepublishFault(fixture, fixture.Accepted, "acceptance", "acceptance.json", field, value);
        var before = Snapshot(fixture.Accepted);
        AssertVerifyRejected(await CoverageFanIn.VerifyAsync(fixture.Verify()));
        Assert.Equal(before, Snapshot(fixture.Accepted));
    }

    private static async Task RepublishFault(Fixture fixture, string directory, string stage, string artifact,
        string field, string value)
    {
        var files = Payload(directory);
        var node = JsonNode.Parse(files[artifact])!;
        var path = field.Split('.');
        var parent = node;
        foreach (var part in path[..^1]) parent = parent is JsonArray ? parent[int.Parse(part)]! : parent[part]!;
        if (parent is JsonArray) parent[int.Parse(path[^1])] = JsonNode.Parse(value);
        else parent[path[^1]] = JsonNode.Parse(value);
        files[artifact] = JsonSerializer.SerializeToUtf8Bytes(node);
        await PublishAsync(fixture, directory, stage, files, replace: true);
    }

    private static Dictionary<string, byte[]> Payload(string directory) =>
        Directory.EnumerateFiles(directory).Where(path => !Path.GetFileName(path).StartsWith('.')
            && Path.GetFileName(path) != CoverageFanInIO.CompletionName)
            .ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes, StringComparer.Ordinal);

    private static async Task PublishAsync(Fixture fixture, string directory, string stage,
        Dictionary<string, byte[]> files, bool replace)
    {
        var limits = CoveragePolicyEncoding.Freeze(fixture.Policy).Limits!;
        var bounds = new CoverageFanInBounds(limits.XmlBytes, limits.JsonBytes, limits.TotalBytes, limits.Depth,
            limits.LineRecordsPerReport, limits.XmlElementsPerReport, limits.AttributesPerElement,
            limits.TokenCharacters, limits.BranchRecordsPerReport, limits.TotalRecords);
        await CoverageFanInPublication.PublishAsync(directory, fixture.Repository, stage,
            Guid.NewGuid().ToString("N"), CoveragePolicyEncoding.Digest(fixture.Policy), files, replace, bounds, CancellationToken.None);
    }

    [Theory]
    [InlineData("C:/agent/work")]
    [InlineData(@"C:\agent\work")]
    [InlineData(@"\\server\share\repo")]
    public async Task PortableImportAcceptsDeclaredForeignAbsoluteRootsWithoutClaimingLocalExecution(string sourceRoot)
    {
        using var fixture = await inputs.CreateFixtureAsync();
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        var transported = fixture.CopyDirectory(fixture.Captured, "transported");
        var manifestPath = Path.Join(transported, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllBytes(manifestPath))!;
        manifest["sourceRoot"] = sourceRoot;
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        var output = Path.Join(fixture.Temp.Path, "imported");
        var result = await CoverageFanIn.CaptureAsync(new(fixture.Policy, fixture.Repository, output, "primary",
            ImportDirectory: transported, OriginalSourceRoot: sourceRoot));
        Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
        Assert.True(result.Effects.Imported);
        Assert.Equal(CoverageObservation.TrustedProducer, result.Observation);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(fixture.Compose() with
        { PrimaryCaptureDirectory = output })).Outcome);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("hits")]
    [InlineData("line-number")]
    [InlineData("filename")]
    public async Task ImportedPrimaryMustContainValidMeasurablePointsDespiteMatchingPayloadHashes(string defect)
    {
        using var fixture = await inputs.CreateFixtureAsync();
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        var transported = fixture.CopyDirectory(fixture.Captured, "transported");
        var reportPath = Path.Join(transported, "coverage.cobertura.xml");
        var report = System.Xml.Linq.XDocument.Load(reportPath);
        switch (defect)
        {
            case "root": report.Root!.Name = "other"; break;
            case "hits": report.Descendants("line").Single().SetAttributeValue("hits", "-1"); break;
            case "line-number": report.Descendants("line").Single().SetAttributeValue("number", "0"); break;
            default: report.Descendants("class").Single().SetAttributeValue("filename", "../outside.cs"); break;
        }
        report.Save(reportPath);
        var manifestPath = Path.Join(transported, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllBytes(manifestPath))!;
        manifest["files"]!["coverage.cobertura.xml"] = Hash(File.ReadAllBytes(reportPath));
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        var output = Path.Join(fixture.Temp.Path, "imported");
        var result = await CoverageFanIn.CaptureAsync(new(fixture.Policy, fixture.Repository, output, "primary",
            ImportDirectory: transported, OriginalSourceRoot: manifest["sourceRoot"]!.GetValue<string>()));
        AssertVerifyRejected(result);
        Assert.False(Directory.Exists(output));
    }

    private static async Task AssertImportRejected(Fixture fixture, string sourceDirectory, string producerId,
        string name, Action<JsonObject>? mutate, bool invalidateAndRehashTimings = false,
        bool addUnknownFile = false, string? originalSourceRoot = null)
    {
        var input = fixture.CopyDirectory(sourceDirectory, "transport-" + name);
        var manifestPath = Path.Join(input, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllBytes(manifestPath))!.AsObject();
        mutate?.Invoke(manifest);
        if (invalidateAndRehashTimings)
        {
            var timingsPath = Path.Join(input, "timings.json");
            var timings = JsonNode.Parse(File.ReadAllBytes(timingsPath))!.AsObject();
            timings["configuration"] = "Debug";
            File.WriteAllText(timingsPath, timings.ToJsonString());
            manifest["files"]!["timings.json"] = Hash(File.ReadAllBytes(timingsPath));
        }
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        if (addUnknownFile) File.WriteAllText(Path.Join(input, "unlisted.txt"), "unexpected");

        var output = Path.Join(fixture.Temp.Path, "imported-" + name);
        var request = new CoverageCaptureRequest(fixture.Policy, fixture.Repository, output, producerId,
            ImportDirectory: input,
            OriginalSourceRoot: originalSourceRoot ?? CoverageRunOutputLease.NormalizePlatformPath(fixture.Repository));
        var result = await CoverageFanIn.CaptureAsync(request);

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
        Assert.False(result.Effects.OutputCreated);
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifyRechecksSourceAfterReadingAcceptedEvidenceWithoutChangingItsInputs(bool changeSource)
    {
        using var fixture = await inputs.CreateFixtureAsync(isolateRepository: true);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(fixture.Capture())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(fixture.Compose())).Outcome);
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.AcceptAsync(fixture.Accept())).Outcome);
        var before = Snapshot(fixture.Captured).Concat(Snapshot(fixture.Composed)).Concat(Snapshot(fixture.Accepted)).ToArray();
        var policy = CoveragePolicyEncoding.Freeze(fixture.Policy);
        var runner = new SourceChangeRunner(() =>
        {
            if (changeSource)
            {
                File.AppendAllText(Path.Join(fixture.Repository, "checks", "Verification.csproj"), "\n<!-- changed during verification -->");
            }
        });
        var request = new CoverageFanInEngineRequest(
            new(CoveragePolicyEncoding.ToElement(policy), CoveragePolicyEncoding.Digest(policy)),
            fixture.Repository, PrimaryCaptureDirectory: fixture.Captured, SupplementaryCaptureDirectories: [],
            ComposedOutputDirectory: fixture.Composed, AcceptedOutputDirectory: fixture.Accepted)
        { IdentityRunner = runner };

        var result = await CoverageFanInEngine.ExecuteAsync("verify", request,
            CoverageTextWriters.Create(TextWriter.Null, TextWriter.Null), CancellationToken.None);

        Assert.True(runner.ObservedSourceIndex);
        Assert.Equal(changeSource ? "Rejected" : "Succeeded", result.Outcome);
        Assert.Equal(!changeSource, result.Verified);
        Assert.False(result.Accepted);
        Assert.False(result.Created);
        Assert.False(result.Committed);
        Assert.True(result.CleanupComplete);
        Assert.Equal(before, Snapshot(fixture.Captured).Concat(Snapshot(fixture.Composed)).Concat(Snapshot(fixture.Accepted)).ToArray());
    }

    private sealed class SourceChangeRunner(Action afterSourceIndex) : ICoverageRunProcessRunner
    {
        private readonly CliWrapCoverageRunProcessRunner _inner = new();
        internal bool ObservedSourceIndex { get; private set; }

        public async Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken token)
        {
            var result = await _inner.RunAsync(request, token);
            if (!ObservedSourceIndex && request.FileName == "git" && request.Arguments.Contains("ls-files"))
            {
                ObservedSourceIndex = true;
                afterSourceIndex();
            }
            return result;
        }
    }

    private static void AssertVerifyRejected(CoverageFanInResult result)
    {
        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
        Assert.False(result.Effects.OutputCreated);
        Assert.False(result.Effects.GenerationCommitted);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string[] Snapshot(string directory) => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        .Select(path => (Path: Path.GetRelativePath(directory, path), Hash: Hash(File.ReadAllBytes(path))))
        .OrderBy(item => item.Path, StringComparer.Ordinal)
        .Select(item => item.Path + ":" + item.Hash).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepublishedFaultInputsVerifyBeforeMutation(bool patch)
    {
        using var fixture = await inputs.CreateAsync(patch ? Through.PatchAcceptance : Through.Acceptance);
        var result = await CoverageFanIn.VerifyAsync(fixture.Verify());
        Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
        Assert.True(result.Verified);
    }

    /// <summary>Last valid stage needed by one corruption case.</summary>
    internal enum Through { Capture, Composition, Acceptance, PatchAcceptance }

    /// <summary>
    /// Owns one immutable Git source template and healthy payloads for fault-injection cases.
    /// Per-case artifact stores and run identities remain private. Cases that mutate Git receive a clone.
    /// </summary>
    public sealed class FaultInputs : IDisposable
    {
        private readonly Dictionary<bool, Fixture> _baselines = new();
        private readonly Lazy<Task<Fixture>> _template = new(CreateTemplateAsync);

        /// <summary>Creates a case with a unique run identity and artifact store.</summary>
        /// <param name="isolateRepository">Clone the immutable source for a case that mutates Git state.</param>
        internal async Task<Fixture> CreateFixtureAsync(bool isolateRepository = false) =>
            await Fixture.CreateFromTemplateAsync(await _template.Value, isolateRepository);

        /// <summary>
        /// Publishes the original payloads in a fresh store. Every case owns its directories, file
        /// identities, generation markers and registrations. The Git source stays read-only.
        /// </summary>
        internal async Task<Fixture> CreateAsync(Through stage)
        {
            var patch = stage == Through.PatchAcceptance;
            if (!_baselines.TryGetValue(patch, out var baseline))
            {
                baseline = await CreateBaselineAsync(patch);
                _baselines.Add(patch, baseline);
            }

            return await CoverageFanInFixture.PrepareAsync(new Fixture(baseline), async row =>
            {
                await PublishAsync(row, row.Captured, "capture", Payload(baseline.Captured), replace: false);
                if (stage >= Through.Composition)
                    await PublishAsync(row, row.Composed, "composition", Payload(baseline.Composed), replace: false);
                if (stage >= Through.Acceptance)
                    await PublishAsync(row, row.Accepted, "acceptance", Payload(baseline.Accepted), replace: false);
            });
        }

        private static async Task<Fixture> CreateTemplateAsync()
        {
            var template = await Fixture.Create();
            template.ReleaseArtifactHome();
            return template;
        }

        private async Task<Fixture> CreateBaselineAsync(bool patch) =>
            await CoverageFanInFixture.PrepareAsync(await CreateFixtureAsync(isolateRepository: patch), async baseline =>
            {
                if (patch) await baseline.SelectPatch();
                Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.CaptureAsync(baseline.Capture())).Outcome);
                Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(baseline.Compose())).Outcome);
                Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.AcceptAsync(baseline.Accept())).Outcome);
                baseline.ReleaseArtifactHome();
            });

        /// <inheritdoc />
        public void Dispose()
        {
            foreach (var baseline in _baselines.Values) baseline.Dispose();
            if (_template.IsValueCreated && _template.Value.IsCompletedSuccessfully)
                _template.Value.Result.Dispose();
        }
    }

    /// <summary>Owns one case's artifact store and a fresh or explicitly read-only repository.</summary>
    internal sealed class Fixture : CoverageFanInFixture
    {
        internal Fixture(Fixture? baseline = null) : base(baseline?.Repository)
        {
            if (baseline is not null) Policy = baseline.Policy;
        }

        internal string Report => TestPathUtils.PathUnder(Temp.Path, "producer", "coverage.xml");
        internal string Timings => TestPathUtils.PathUnder(Temp.Path, "producer", "timings.json");
        internal string Captured => TestPathUtils.PathUnder(Temp.Path, "captured");
        internal string Composed => TestPathUtils.PathUnder(Temp.Path, "composed");
        internal string Accepted => TestPathUtils.PathUnder(Temp.Path, "accepted");
        internal CoverageFanInPolicy Policy { get; private set; } = null!;
        internal static Task<Fixture> Create() =>
            PrepareAsync(new Fixture(), fixture => fixture.InitializeAsync());

        internal static Task<Fixture> CreateFromTemplateAsync(Fixture template, bool isolateRepository)
        {
            var fixture = isolateRepository ? new Fixture() : new Fixture(template);
            return PrepareAsync(fixture, row => row.InitializeFromTemplateAsync(template, isolateRepository));
        }

        private async Task InitializeAsync()
        {
            Temp.WriteFile("repo/checks/Verification.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            await GitAsync("init");
            await GitAsync("add", ".");
            await CommitAsync("fixture");
            Policy = new(await CoverageFanInFixtureSource.ReadAsync(Repository),
                new("local", "workflow-tests", Guid.NewGuid().ToString("N"), 1), ["checks/Verification.csproj"], [], new(CoverageGateMode.AggregateOnly));
            WriteProducerInputs();
        }

        private async Task InitializeFromTemplateAsync(Fixture template, bool isolateRepository)
        {
            if (isolateRepository)
            {
                var clone = await TestGitCommandRunner.RunAsync(Temp.Path,
                    ["clone", "--local", template.Repository, Repository],
                    TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), isolateSystemAndGlobalConfig: true);
                Assert.True(clone.ExitCode == 0, clone.StandardError);
            }

            Policy = template.Policy with
            {
                Run = new("local", "workflow-tests", Guid.NewGuid().ToString("N"), 1)
            };
            WriteProducerInputs();
        }

        private void WriteProducerInputs()
        {
            Temp.WriteFile("producer/coverage.xml", """<coverage lines-covered="1" lines-valid="1" branches-covered="2" branches-valid="2" line-rate="1" branch-rate="1"><packages><package name="Example"><classes><class name="Example" filename="src/Example.cs"><lines><line number="1" hits="1" branch="true" condition-coverage="100% (2/2)"/></lines></class></classes></package></packages></coverage>""");
            Temp.WriteFile("producer/timings.json", """{"configuration":"Release","coverageDriver":"collector","merge":{"exitCode":0},"artifacts":{"coverageFiles":1},"projects":[{"project":"checks/Verification.csproj","exitCode":0,"executionStatus":"completed","coverageArtifactStatus":"produced"}]}""");
        }

        internal CoverageCaptureRequest Capture() => new(Policy, Repository, Captured, "primary", Report, Timings);
        internal void SetSupplements(IReadOnlyList<CoverageSupplement> supplements) =>
            Policy = Policy with { Supplements = supplements };
        internal async Task<string> CaptureSupplement(CoverageSupplement supplement, string outputName)
        {
            var output = TestPathUtils.PathUnder(Temp.Path, outputName);
            var request = new CoverageCaptureRequest(Policy, Repository, output, supplement.Id,
                CoveragePath: Report, RawCoveragePath: Report);
            var result = await CoverageFanIn.CaptureAsync(request);
            Assert.Equal(CoverageOperationOutcome.Succeeded, result.Outcome);
            return output;
        }
        internal string CopyDirectory(string source, string name)
        {
            var destination = TestPathUtils.PathUnder(Temp.Path, name);
            Directory.CreateDirectory(destination);
            foreach (var path in Directory.EnumerateFiles(source))
                File.Copy(path, TestPathUtils.PathUnder(destination, Path.GetFileName(path)));
            return destination;
        }
        internal CoverageComposeRequest Compose() => new(Policy, Repository, Captured, [], Composed);
        internal CoverageAcceptRequest Accept() => new(Policy, Repository, Captured, [], Composed, Accepted);
        internal CoverageVerifyRequest Verify() => new(Policy, Repository, Captured, [], Composed, Accepted);
        internal async Task<string> ConfigureFsmonitor()
        {
            const string hook = "appsurface-test-fsmonitor";
            File.WriteAllText(Path.Join(Repository, ".git", "hooks", hook),
                "#!/bin/sh\nprintf ran > .git/appsurface-fsmonitor-ran\nprintf 'test-token\\0/\\0'\n");
            // Git evaluates the hook with its POSIX shell, including on Git for Windows.
            await GitAsync("config", "core.fsmonitor", ". .git/hooks/" + hook);
            await GitAsync("status", "--porcelain", "--untracked-files=all");
            return Path.Join(Repository, ".git", "appsurface-fsmonitor-ran");
        }
        internal async Task SelectPatch(string source = "public class Example { }\n")
        {
            Temp.WriteFile("repo/src/Example.cs", source);
            await GitAsync("add", ".");
            await CommitAsync("measurable source");
            Policy = Policy with
            {
                Source = await CoverageFanInFixtureSource.ReadAsync(Repository),
                Gate = new(CoverageGateMode.AggregateAndPatch, DiffBase: "HEAD^")
            };
        }
    }
}
